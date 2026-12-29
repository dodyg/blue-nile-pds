using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.Xrpc;
using Microsoft.EntityFrameworkCore;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public static class SpaceUpdate
{
    public static Dictionary<string, object> ForWriter(SpaceWriter writer, string? previous = null)
    {
        var update = new Dictionary<string, object>
        {
            ["$type"] = writer.Removed ? "com.atproto.space.defs#repoRemoved" : "com.atproto.space.defs#repoWrite",
            ["repo"] = writer.Did, ["spaceRev"] = writer.SpaceRev
        };
        if (!writer.Removed)
        {
            update["repoRev"] = writer.RepoRev!;
            update["data"] = new Dictionary<string, string> { ["$bytes"] = SpaceWireJson.EncodeBytes(writer.Digest!) };
        }
        if (previous is not null)
            update["prevSpaceRev"] = previous;
        return update;
    }

    public static Dictionary<string, object> Deleted() =>
        new() { ["$type"] = "com.atproto.space.notifySpaceUpdate#spaceDeleted" };

    public static Dictionary<string, object> Expired(string rev) =>
        new() { ["$type"] = "com.atproto.space.notifySpaceUpdate#registrationExpired", ["spaceRev"] = rev };
}

public sealed partial class SpaceAuthorityRepository
{
    public Task RecordWriterAsync(SpaceReference reference, string writerDid, string repoRev, byte[] digest,
        SpaceAuthorityView authorized, CancellationToken ct) =>
        MutateAsync(reference, async (space, token) =>
        {
            var row = await FindActiveAsync(space, token);
            await AssertDecisionCurrentAsync(reference, writerDid, authorized, token);
            await RecordWriterCoreAsync(row, writerDid, repoRev, digest, token);
        }, ct);

    /// <summary>
    /// Keeps where the repo of someone who may not write now has got to, for when they may again. A stranger's isn't kept, and a writer
    /// removed on purpose stays out. A row without a space revision was never in the writer set.
    /// </summary>
    public Task HoldWriterAsync(SpaceReference reference, string writerDid, string repoRev, byte[] digest, SpaceAuthorityView authorized, CancellationToken ct) =>
        MutateAsync(reference, async (space, token) =>
        {
            var row = await FindActiveAsync(space, token);
            await AssertDecisionCurrentAsync(reference, writerDid, authorized, token);
            var writer = await db.SpaceWriters.FindAsync([space, writerDid], token);
            if (writer is null)
            {
                var known = authorized.TakenDown || authorized.Policy.Type == Member && authorized.MemberWrite is not null ||
                    authorized.Policy.Type == Group && await repo.IsGroupMemberAsync(writerDid, token);
                if (!known)
                    return;
                db.SpaceWriters.Add(new SpaceWriter { Space = space, Did = writerDid, SpaceRev = "", RepoRev = repoRev, Digest = digest, Removed = true });
                return;
            }

            if (writer.Digest is null)
                return;
            if (string.CompareOrdinal(repoRev, writer.RepoRev) > 0)
            {
                writer.RepoRev = repoRev;
                writer.Digest = digest;
            }
            await RemoveTrackedWriterAsync(row, writerDid, true, token);
        }, ct);

    /// <summary>For a writer the managing app refused: when their takedown ends, they wait for a write that it accepts.</summary>
    public async Task ForgetHeldWriterAsync(SpaceReference reference, string writerDid, CancellationToken ct)
    {
        var space = OwnedSpace(reference);
        await db.SpaceWriters.Where(writer => writer.Space == space && writer.Did == writerDid && writer.Removed)
            .ExecuteUpdateAsync(set => set.SetProperty(writer => writer.Digest, (byte[]?)null), ct);
    }

    public async Task<List<SpaceWriter>> ListWritersAsync(SpaceReference reference, string? cursor, int limit, CancellationToken ct)
    {
        var space = OwnedSpace(reference);
        _ = await GetAsync(reference, null, ct);
        var writers = db.SpaceWriters.AsNoTracking().Where(row => row.Space == space && row.SpaceRev != "");
        if (cursor is not null)
            writers = writers.Where(row => string.Compare(row.SpaceRev, cursor) > 0);
        return await writers.OrderBy(row => row.SpaceRev).Take(limit).ToListAsync(ct);
    }

    public Task<SpaceRegistration?> GetRegistrationAsync(string space, string endpoint, string token, CancellationToken ct) =>
        db.SpaceRegistrations.AsNoTracking().SingleOrDefaultAsync(row =>
            row.Space == space && row.Endpoint == endpoint && row.Token == token, ct);

    public async Task<string?> RegisterAsync(SpaceReference reference, string endpoint, string registrationToken,
        string? member, SpaceAuthorityView authorized, long expires, bool confirmed, CancellationToken ct)
    {
        string? revision = null;
        await MutateAsync(reference, async (space, token) =>
        {
            var row = await FindActiveAsync(space, token);
            await AssertDecisionCurrentAsync(reference, member, authorized, token);
            var registration = await db.SpaceRegistrations.FindAsync([space, endpoint, registrationToken], token);
            if (registration is null)
            {
                if (!confirmed)
                    throw new XRPCError(ResponseType.NotEnoughResources, "RegistrationChanged", "The registration changed. Retry the request.");
                registration = new SpaceRegistration { Space = space, Endpoint = endpoint, Token = registrationToken };
                db.SpaceRegistrations.Add(registration);
            }
            registration.Expires = Math.Max(registration.Expires, expires);
            registration.Version = Guid.NewGuid();
            revision = row.Rev;
        }, ct);
        return revision;
    }

    public async Task WithdrawAsync(SpaceReference reference, string endpoint, string token, Guid expectedVersion, CancellationToken ct)
    {
        var space = OwnedSpace(reference);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await RemoveRegistrationAsync(space, endpoint, token, expectedVersion, ct);
        await tx.CommitAsync(ct);
    }

    public Task<List<SpaceSyncDelivery>> GetDueDeliveriesAsync(long now, int limit, CancellationToken ct) =>
        db.SpaceSyncDeliveries.AsNoTracking().Where(row => row.NextAttempt <= now)
            .OrderBy(row => row.NextAttempt).ThenBy(row => row.Rev).Take(limit).ToListAsync(ct);

    public async Task FinishDeliveryAsync(SpaceSyncDelivery delivery, long? retryAt, Guid? removeRegistrationVersion,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = db.SpaceSyncDeliveries.Where(row => row.Space == delivery.Space && row.Rev == delivery.Rev &&
            row.Endpoint == delivery.Endpoint && row.Token == delivery.Token && row.Attempts == delivery.Attempts);
        if (retryAt is { } retry)
            await rows.ExecuteUpdateAsync(set => set.SetProperty(row => row.NextAttempt, retry)
                .SetProperty(row => row.Attempts, row => row.Attempts + 1), ct);
        else if (await rows.ExecuteDeleteAsync(ct) != 0 && removeRegistrationVersion is { } version)
            await RemoveRegistrationAsync(delivery.Space, delivery.Endpoint, delivery.Token, version, ct);
        await tx.CommitAsync(ct);
    }

    private async Task RemoveRegistrationAsync(string space, string endpoint, string token, Guid version, CancellationToken ct)
    {
        if (await db.SpaceRegistrations.Where(row => row.Space == space && row.Endpoint == endpoint &&
            row.Token == token && row.Version == version).ExecuteDeleteAsync(ct) != 0)
            await db.SpaceSyncDeliveries.Where(row => row.Space == space && row.Endpoint == endpoint && row.Token == token)
                .ExecuteDeleteAsync(ct);
    }

    private async Task AssertDecisionCurrentAsync(SpaceReference reference, string? member, SpaceAuthorityView authorized,
        CancellationToken ct)
    {
        var current = await GetAsync(reference, member, ct, exposeDeleted: true);
        if (current.Policy.Value.GetRawText() != authorized.Policy.Value.GetRawText() ||
            current.MemberRead != authorized.MemberRead || current.MemberWrite != authorized.MemberWrite || current.TakenDown != authorized.TakenDown)
            throw new XRPCError(ResponseType.NotEnoughResources, "PolicyChanged", "The space policy changed. Retry the request.");
    }

    private async Task RecordWriterCoreAsync(SpaceAuthority row, string writerDid, string repoRev, byte[] digest, CancellationToken ct)
    {
        var writer = await db.SpaceWriters.FindAsync([row.Space, writerDid], ct);
        if (writer is not null && string.CompareOrdinal(repoRev, writer.RepoRev) <= 0)
        {
            if (writer.Removed && writer.Digest is not null)
                await ListWriterAsync(row, writer, ct);
            return;
        }

        if (writer is null)
        {
            writer = new SpaceWriter { Space = row.Space, Did = writerDid, SpaceRev = "" };
            db.SpaceWriters.Add(writer);
        }
        writer.RepoRev = repoRev;
        writer.Digest = digest;
        await ListWriterAsync(row, writer, ct);
    }

    private async Task ListWriterAsync(SpaceAuthority row, SpaceWriter writer, CancellationToken ct)
    {
        var previous = row.Rev;
        row.Rev = TID.NextStr(previous);
        writer.SpaceRev = row.Rev;
        writer.Removed = false;
        await QueueUpdateAsync(row, SpaceUpdate.ForWriter(writer, previous), ct);
    }

    private async Task QueueUpdateAsync(SpaceAuthority row, Dictionary<string, object> update, CancellationToken ct)
    {
        if (row.Deleted)
            await db.SpaceSyncDeliveries.Where(delivery => delivery.Space == row.Space).ExecuteDeleteAsync(ct);
        var registrations = await db.SpaceRegistrations.AsNoTracking().Where(registration => registration.Space == row.Space).ToListAsync(ct);
        if (registrations.Count == 0)
            return;

        var json = JsonSerializer.Serialize(update, SpaceWireJson.Options);
        db.SpaceSyncDeliveries.AddRange(registrations.Select(registration => new SpaceSyncDelivery
        {
            Space = row.Space, Rev = row.Rev!, Endpoint = registration.Endpoint, Token = registration.Token,
            UpdateJson = json, Deleted = row.Deleted
        }));
    }
}
