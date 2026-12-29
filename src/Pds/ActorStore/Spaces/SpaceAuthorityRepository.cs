using System.Text.Json;
using System.Text.Json.Serialization;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using Microsoft.EntityFrameworkCore;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed record SpaceAuthorityView(AuthorityPolicy Policy, string? Rev, bool? MemberRead, bool? MemberWrite, bool TakenDown = false);
public sealed record SpaceListing(string Space,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RepoRev,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Data,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SpaceRev);
public sealed record SpaceMemberChange(string Did, bool? Read, bool? Write);

public sealed partial class SpaceAuthorityRepository(ActorStoreDb db, string did, SpaceWriterRepository repo)
{
    public Task CreateAsync(SpaceReference reference, AuthorityPolicy policy, CancellationToken ct, string? groupMember = null) =>
        MutateAsync(reference, async (space, token) =>
        {
            if (await RequireAsync(reference, groupMember, SpaceManagement.Create, token) is { } member)
                member.CheckPolicy(reference, null, policy);
            if (await db.SpaceAuthorities.FindAsync([space], token) is not null)
                throw Error("SpaceAlreadyExists", "A space already exists at this reference.");

            var row = new SpaceAuthority { Space = space, PolicyJson = policy.Value.GetRawText() };
            db.SpaceAuthorities.Add(row);
            await PublishAsync(reference, row, policy, token);
            await SyncGroupIndexAsync(token);
        }, ct);

    public Task UpdateAsync(SpaceReference reference, AuthorityPolicy policy, CancellationToken ct, string? groupMember = null) =>
        MutateAsync(reference, async (space, token) =>
        {
            var row = await FindActiveAsync(space, token);
            var prior = Parse(JsonSerializer.Deserialize<JsonElement>(row.PolicyJson));
            if (await RequireAsync(reference, groupMember, SpaceManagement.Update, token) is { } member)
                member.CheckPolicy(reference, prior, policy);
            if (prior.Type == Group && policy.Type != Group && SpaceWriterRepository.HoldsGroup(reference))
                throw Error("InvalidRequest", "A group's meta and members spaces must keep a group policy.");
            if (prior.Type != policy.Type)
            {
                await db.SpaceMembers.Where(member => member.Space == space).ExecuteDeleteAsync(token);
                // Nobody here can tell whether a managing app takes back those the old policy held out.
                if (policy.Type == Managed)
                    await db.SpaceWriters.Where(writer => writer.Space == space && writer.Removed)
                        .ExecuteUpdateAsync(set => set.SetProperty(writer => writer.Digest, (byte[]?)null), token);
            }

            var holdsMembers = reference == MembersReference();
            var admin = GroupAdmin.None;
            if (holdsMembers)
                admin = await repo.FindGroupAdminAsync(token);
            row.PolicyJson = policy.Value.GetRawText();
            await db.SaveChangesAsync(token);
            if (holdsMembers)
                await repo.RequireGroupAdminAsync(admin, token);
            await PublishAsync(reference, row, policy, token);
            await SyncGroupIndexAsync(token);
            await SyncWritersAsync(space, null, token);
        }, ct);

    public Task DeleteAsync(SpaceReference reference, CancellationToken ct, string? groupMember = null) =>
        MutateAsync(reference, async (space, token) =>
        {
            await RequireAsync(reference, groupMember, SpaceManagement.Delete, token);
            var row = await FindActiveAsync(space, token);
            if (SpaceWriterRepository.HoldsGroup(reference) && await repo.IsGroupSpaceAsync(reference, token))
                throw Error("InvalidRequest", "A group's meta and members spaces cannot be deleted.");
            row.Deleted = true;
            row.Rev = TID.NextStr(row.Rev);
            await QueueUpdateAsync(row, SpaceUpdate.Deleted(), token);
            await db.SpaceMembers.Where(member => member.Space == space).ExecuteDeleteAsync(token);
            await db.SpaceWriters.Where(writer => writer.Space == space).ExecuteDeleteAsync(token);
            await db.SpaceRecordBlobs.Where(blob => blob.Space == space).ExecuteDeleteAsync(token);
            await db.SpaceRecords.Where(record => record.Space == space).ExecuteDeleteAsync(token);
            await db.SpaceRepos.Where(item => item.Space == space).ExecuteDeleteAsync(token);
            await db.SpaceRepoOps.Where(op => op.Space == space).ExecuteDeleteAsync(token);
            await db.SpaceWriterNotifications.Where(message => message.Space == space).ExecuteDeleteAsync(token);
            await SyncGroupIndexAsync(token);
        }, ct);

    public Task RemoveWriterAsync(SpaceReference reference, string writerDid, CancellationToken ct, string? groupMember = null) =>
        MutateAsync(reference, async (space, token) =>
        {
            await RequireAsync(reference, groupMember, SpaceManagement.Update, token);
            var row = await FindActiveAsync(space, token);
            await RemoveTrackedWriterAsync(row, writerDid, false, token);
        }, ct);

    public Task UpdateMembersAsync(SpaceReference reference, IReadOnlyList<SpaceMemberChange> changes, CancellationToken ct, string? groupMember = null) =>
        MutateAsync(reference, async (space, token) =>
        {
            var manager = await RequireAsync(reference, groupMember, SpaceManagement.Update, token);
            var row = await FindActiveAsync(space, token);
            var policy = AsMemberPolicy(row);
            foreach (var change in changes.GroupBy(change => change.Did).Select(group => group.Last()))
            {
                var current = await db.SpaceMembers.FindAsync([space, change.Did], token);
                var (read, write) = (current?.Read ?? policy.PublicRead, current?.Write ?? policy.PublicWrite);
                if (manager?.MayRead(reference) == false && ((change.Read ?? policy.PublicRead) && !read || (change.Write ?? policy.PublicWrite) && !write))
                    throw GroupMember.Refuse("ScopeNotHeld", "Your roles don't have the access you are giving.");
                if (change.Read is null || change.Write is null)
                {
                    if (current is not null)
                    {
                        db.SpaceMembers.Remove(current);
                        // Someone who was only blocked is listed again where their repo is by now.
                        await RemoveTrackedWriterAsync(row, change.Did, !policy.PublicWrite || !write, token);
                    }
                    continue;
                }
                if (current is null)
                {
                    current = new SpaceMember { Did = change.Did, Space = space };
                    db.SpaceMembers.Add(current);
                }
                current.Read = change.Read.Value;
                current.Write = change.Write.Value;
                if (!current.Write)
                    await RemoveTrackedWriterAsync(row, change.Did, true, token);
            }

            await db.SaveChangesAsync(token);
            await SyncWritersAsync(space, changes.Select(change => GroupRecords.MemberKey(change.Did)).ToHashSet(), token);
            await PublishAsync(reference, row, policy, token);
        }, ct);

    public Task<bool> IsDeletedAsync(SpaceReference reference, CancellationToken ct)
    {
        var space = OwnedSpace(reference);
        return db.SpaceAuthorities.AnyAsync(row => row.Space == space && row.Deleted, ct);
    }

    public async Task<SpaceAuthorityView> GetAsync(SpaceReference reference, string? memberDid, CancellationToken ct,
        bool exposeDeleted = false)
    {
        var space = OwnedSpace(reference);
        var state = await (from row in db.SpaceAuthorities.AsNoTracking()
                           where row.Space == space
                           join member in db.SpaceMembers.AsNoTracking().Where(item => item.Did == memberDid)
                               on row.Space equals member.Space into matching
                           from member in matching.DefaultIfEmpty()
                           select new { row.PolicyJson, row.Rev, row.Deleted, Read = (bool?)member.Read, Write = (bool?)member.Write })
            .SingleOrDefaultAsync(ct);
        if (state?.Deleted == true && exposeDeleted)
            throw Error("SpaceDeleted", "The space has been deleted.");
        if (state is null || state.Deleted)
            throw Error("SpaceNotFound", "The space was not found.");

        var policy = Parse(JsonSerializer.Deserialize<JsonElement>(state.PolicyJson));
        if (policy.Type == Group && memberDid is not null)
        {
            var (read, write) = GroupAccess(policy, await repo.GetGroupRolesAsync(memberDid, ct));
            return new(policy, state.Rev, read, write, await repo.IsTakenDownAsync(memberDid, reference, ct));
        }
        return new(policy, state.Rev, state.Read, state.Write, memberDid is not null && await repo.IsTakenDownAsync(memberDid, reference, ct));
    }

    public async Task<List<SpaceMember>> ListMembersAsync(SpaceReference reference, string? cursor, int limit, CancellationToken ct)
    {
        var space = OwnedSpace(reference);
        _ = AsMemberPolicy(await FindActiveAsync(space, ct));
        var members = db.SpaceMembers.AsNoTracking().Where(row => row.Space == space);
        if (cursor is not null)
            members = members.Where(row => string.Compare(row.Did, cursor) > 0);

        return await members.OrderBy(row => row.Did).Take(limit).ToListAsync(ct);
    }

    public async Task<List<SpaceListing>> ListSpacesAsync(string? authority, string? type, string? cursor, int limit,
        CancellationToken ct)
    {
        var hosted = db.SpaceAuthorities.Where(row => !row.Deleted).Select(row => row.Space);
        var participation = db.SpaceRepos.Select(row => row.Space);
        var spaces = hosted.Union(participation);
        if (authority is not null)
        {
            var prefix = $"at:space/{authority}/";
            spaces = spaces.Where(space => space.StartsWith(prefix));
        }
        if (type is not null)
        {
            var marker = $"/{type}/";
            spaces = spaces.Where(space => space.Contains(marker));
        }
        if (cursor is not null)
            spaces = spaces.Where(space => string.Compare(space, cursor) > 0);

        var page = await (from space in spaces
                          join host in db.SpaceAuthorities.Where(row => !row.Deleted) on space equals host.Space into hosts
                          from host in hosts.DefaultIfEmpty()
                          join writer in db.SpaceRepos on space equals writer.Space into writers
                          from writer in writers.DefaultIfEmpty()
                          orderby space
                          select new { Space = space, SpaceRev = host.Rev, RepoRev = writer.Rev, writer.HashState })
            .Take(limit).ToListAsync(ct);
        return page.Select(row => new SpaceListing(row.Space, row.RepoRev,
            row.HashState is null ? null : new SpaceSetHash(row.HashState).GetDigest(), row.SpaceRev)).ToList();
    }

    private async Task<GroupMember?> RequireAsync(SpaceReference reference, string? groupMember, SpaceManagement operation, CancellationToken ct)
    {
        if (groupMember is null)
            return null;

        var member = await repo.RequireGroupMemberAsync(groupMember, reference, ct);
        if (!member.MayManage(reference, operation))
            throw GroupMember.Refuse("Forbidden", $"Your roles don't let you {operation.ToString().ToLowerInvariant()} this space.");
        return member;
    }

    private async Task MutateAsync(SpaceReference reference, Func<string, CancellationToken, Task> mutate, CancellationToken ct)
    {
        var space = OwnedSpace(reference);
        if (db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Space authority mutations require a clean actor context.");
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await mutate(space, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task PublishAsync(SpaceReference reference, SpaceAuthority row, AuthorityPolicy policy, CancellationToken ct)
    {
        var writes = await PublicationWritesAsync(reference, policy, ct);
        if (writes.Count == 0)
            return;

        var commit = await repo.ApplyWithinTransactionAsync(reference, writes, ct);
        await RecordWriterCoreAsync(row, did, commit.Rev, commit.Data, ct);
    }

    private async Task<List<SpaceWrite>> PublicationWritesAsync(SpaceReference reference, AuthorityPolicy policy, CancellationToken ct)
    {
        var space = reference.ToString();
        var records = await db.SpaceRecords.AsNoTracking().Where(record => record.Space == space &&
            (record.Collection == SpaceWriterRepository.PolicyCollection || record.Collection == SpaceWriterRepository.MemberCollection))
            .ToDictionaryAsync(record => (record.Collection, record.Rkey), ct);
        var desired = new Dictionary<(string Collection, string Key), JsonElement>();
        if (policy.PublishPolicy)
        {
            desired[(SpaceWriterRepository.PolicyCollection, "self")] = JsonSerializer.SerializeToElement(
                new Dictionary<string, object> { ["$type"] = SpaceWriterRepository.PolicyCollection, ["policy"] = policy.Value });
        }
        if (policy.PublishMembers)
        {
            var members = await db.SpaceMembers.AsNoTracking().Where(member => member.Space == space).ToListAsync(ct);
            foreach (var member in members)
            {
                desired[(SpaceWriterRepository.MemberCollection, member.Did.Replace("%3A", ":", StringComparison.Ordinal))] =
                    JsonSerializer.SerializeToElement(new Dictionary<string, object>
                    {
                        ["$type"] = SpaceWriterRepository.MemberCollection,
                        ["read"] = member.Read, ["write"] = member.Write
                    });
            }
        }

        var writes = new List<SpaceWrite>();
        foreach (var (key, record) in desired)
        {
            if (!records.TryGetValue(key, out var current) ||
                !current.Content.AsSpan().SequenceEqual(CanonicalDagCbor.Encode(record)))
                writes.Add(new(ParseRecordUri(reference, key), SpaceWriteAction.Put, record));
        }
        foreach (var key in records.Keys)
        {
            if (!desired.ContainsKey(key))
                writes.Add(new(ParseRecordUri(reference, key), SpaceWriteAction.Delete));
        }
        return writes;
    }

    /// <summary>A writer who is only held out comes back with their access.</summary>
    private async Task RemoveTrackedWriterAsync(SpaceAuthority row, string writerDid, bool held, CancellationToken ct)
    {
        var writer = await db.SpaceWriters.FindAsync([row.Space, writerDid], ct);
        if (writer is null)
            return;
        if (!held)
            writer.Digest = null;
        if (writer.Removed)
            return;

        var previous = row.Rev;
        row.Rev = TID.NextStr(previous);
        writer.SpaceRev = row.Rev;
        writer.Removed = true;
        await QueueUpdateAsync(row, SpaceUpdate.ForWriter(writer, previous), ct);
    }

    private SpaceRecordUri ParseRecordUri(SpaceReference reference, (string Collection, string Key) key) =>
        SpaceRecordUri.TryParse($"{reference}/{did}/{key.Collection}/{key.Key}", out var uri) ? uri :
            throw Error("InvalidRequest", "A member DID cannot be represented as a record key.");

    private async Task<SpaceAuthority> FindActiveAsync(string space, CancellationToken ct)
    {
        var row = await db.SpaceAuthorities.FindAsync([space], ct);
        return row is not null && !row.Deleted ? row : throw Error("SpaceNotFound", "The space was not found.");
    }

    private static AuthorityPolicy AsMemberPolicy(SpaceAuthority row)
    {
        var policy = Parse(JsonSerializer.Deserialize<JsonElement>(row.PolicyJson));
        return policy.Type == Member ? policy : throw Error("PolicyMismatch", "The space does not use a member policy.");
    }

    private string OwnedSpace(SpaceReference reference) => reference.Authority == did ? reference.ToString() :
        throw Error("NotAuthorized", "The account is not the authority of this space.");
}
