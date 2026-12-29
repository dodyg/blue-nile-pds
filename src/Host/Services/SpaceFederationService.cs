using System.Net;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Xrpc;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Services;

public sealed class SpaceFederationService(ActorRepositoryProvider actors, AccountRepository accounts,
    SpaceAuthorizationService authorization, SpaceFederationTransport transport, ServiceJwtBuilder serviceJwt, TimeProvider clock)
{
    public const string NotifyRepo = "com.atproto.space.notifyRepoUpdate";
    public const string NotifyRevoked = "com.atproto.space.notifyCredentialsRevoked";

    public static bool IsRevision(string value) => value.Length == TID.TID_LEN &&
        value.All(c => c is >= '2' and <= '7' or >= 'a' and <= 'z');

    public async Task AdmitAsync(SpaceReference space, string writer, string revision, byte[] digest, CancellationToken ct)
    {
        if (!IsDid(writer) || !IsRevision(revision) || digest.Length != 32)
            throw Error("InvalidRequest", "Expected a writer DID, repo revision, and 32-byte digest.");

        var maximum = clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds() * 1000;
        if (new TID(revision).GetTimestamp() > maximum)
            throw Error("FutureRev", "The repo revision is too far in the future.");

        if (await accounts.GetAccountAsync(space.Authority, new(true, true)) is null || !actors.Exists(space.Authority))
            throw Error("SpaceNotFound", "The space authority is not hosted here.");

        await using var actor = actors.Open(space.Authority);
        var state = await actor.SpaceAuthority.GetAsync(space, writer, ct, exposeDeleted: true);
        var allowed = (await authorization.EvaluateAsync(space, state with { TakenDown = false }, writer, null, ct)).Write;
        if (!allowed || state.TakenDown)
        {
            // This write isn't announced again, so it is kept for when they may write. A managing app's no stands by itself.
            if (allowed || state.Policy.Type != Managed)
                await actor.SpaceAuthority.HoldWriterAsync(space, writer, revision, digest, state, ct);
            else
                await actor.SpaceAuthority.ForgetHeldWriterAsync(space, writer, ct);
            throw new XRPCError(ResponseType.Forbidden, "NotAuthorized", "The repo may not write to this space.");
        }

        await actor.SpaceAuthority.RecordWriterAsync(space, writer, revision, digest, state, ct);
    }

    public async Task RevokeAsync(SpaceReference space, string repo, IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (!IsDid(repo) || await accounts.GetAccountAsync(repo, new(true, true)) is null || !actors.Exists(repo))
            throw new XRPCError(ResponseType.Forbidden, "Forbidden", "The revocation audience is not a repo hosted here.");

        await using var actor = actors.Open(repo);
        await actor.Spaces.RevokeAsync(space, ids, Now(), ct);
    }

    public async Task DispatchAsync(string did, CancellationToken ct)
    {
        if (!actors.Exists(did))
            return;
        await using var actor = actors.Open(did);
        var account = await accounts.GetAccountAsync(did, new(true, true));
        if (account is { SoftDeleted: false, SuspendedAt: null, DeactivatedAt: null })
        {
            foreach (var pending in await actor.Spaces.GetDueNotificationsAsync(Now(), 8, ct))
            {
                var retry = await DispatchWriterAsync(did, pending, ct);
                await actor.Spaces.FinishNotificationAsync(pending, retry ? RetryAt(pending.Attempts) : null, ct);
            }
        }

        await actor.SpaceAuthority.RestoreWritersAsync(ct);
        foreach (var pending in await actor.SpaceAuthority.GetDueDeliveriesAsync(Now(), 8, ct))
            await DispatchCallbackAsync(actor.SpaceAuthority, did, pending, ct);
    }

    private async Task<bool> DispatchWriterAsync(string writer, SpaceWriterNotification pending, CancellationToken ct)
    {
        if (!SpaceReference.TryParse(pending.Space, out var space))
            return false;
        try
        {
            if (await accounts.GetAccountAsync(space.Authority, new(true, true)) is not null)
            {
                await AdmitAsync(space, writer, pending.Rev, pending.Digest, ct);
            }
            else
            {
                var document = await authorization.ResolveDidAsync(space.Authority, false, ct);
                var endpoint = document is null ? null : DidDoc.GetPdsEndpoint(document);
                if (endpoint is null)
                    return true;
                var token = serviceJwt.CreateServiceJwt(writer, space.Authority + "#atproto_pds", NotifyRepo);
                await transport.PostAsync(endpoint, NotifyRepo,
                    new { space = pending.Space, repo = writer, repoRev = pending.Rev, data = pending.Digest }, token, ct);
            }
            return false;
        }
        catch (XRPCError e) when (e.Status == ResponseType.Forbidden || e.Error is "SpaceNotFound" or "SpaceDeleted")
        {
            return false;
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return false;
        }
        catch (Exception e) when (SpaceAuthorizationService.IsResolutionFailure(e, ct) || e is XRPCError)
        {
            return true;
        }
    }

    private async Task DispatchCallbackAsync(SpaceAuthorityRepository repository, string authority, SpaceSyncDelivery pending, CancellationToken ct)
    {
        var account = await accounts.GetAccountAsync(authority, new(true, true));
        if (account is null)
            return;

        var registration = await repository.GetRegistrationAsync(pending.Space, pending.Endpoint, pending.Token, ct);
        if (registration is null)
        {
            await repository.FinishDeliveryAsync(pending, null, null, ct);
            return;
        }

        if (!pending.Deleted && (account.SoftDeleted || account.SuspendedAt is not null || account.DeactivatedAt is not null))
        {
            await repository.FinishDeliveryAsync(pending, RetryAt(pending.Attempts), null, ct);
            return;
        }

        var expired = registration.Expires <= Now();
        object update = expired && !pending.Deleted
            ? SpaceUpdate.Expired(pending.Rev)
            : JsonSerializer.Deserialize<JsonElement>(pending.UpdateJson);
        try
        {
            await transport.PostAsync(pending.Endpoint, "com.atproto.space.notifySpaceUpdate",
                new { space = pending.Space, pending.Token, update }, null, ct);
        }
        catch (Exception e) when (SpaceAuthorizationService.IsResolutionFailure(e, ct))
        {
            await repository.FinishDeliveryAsync(pending, RetryAt(pending.Attempts), null, ct);
            return;
        }

        await repository.FinishDeliveryAsync(pending, null, expired || pending.Deleted ? registration.Version : null, ct);
    }

    private long Now() => clock.GetUtcNow().ToUnixTimeSeconds();

    private long RetryAt(int attempts) => Now() + Math.Min(5L << Math.Min(attempts, 6), 300);
}
