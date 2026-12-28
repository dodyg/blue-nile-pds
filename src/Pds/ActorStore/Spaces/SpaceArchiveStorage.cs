using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed partial class SpaceAuthorityRepository
{
    public async Task<SpaceMetaArchive> ExportMetaAsync(SpaceReference reference, CancellationToken ct)
    {
        var space = OwnedSpace(reference);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var state = await GetAsync(reference, null, ct);
        var members = await db.SpaceMembers.AsNoTracking().Where(row => row.Space == space)
            .Select(row => new SpaceMemberChange(row.Did, row.Read, row.Write)).ToListAsync(ct);
        var writers = await db.SpaceWriters.AsNoTracking().Where(row => row.Space == space && !row.Removed)
            .Select(row => new ArchivedWriter(row.Did, row.RepoRev!, row.Digest!, row.SpaceRev)).ToListAsync(ct);
        await tx.CommitAsync(ct);
        return new(reference, state.Policy, members, writers);
    }

    public Task ImportMetaAsync(SpaceMetaArchive archive, CancellationToken ct) =>
        MutateAsync(archive.Space, async (space, token) =>
        {
            var authority = await db.SpaceAuthorities.FindAsync([space], token);
            var priorOwner = await db.SpaceWriters.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Space == space && row.Did == did, token);
            var currentRepo = await repo.GetLatestCommitAsync(archive.Space, token);
            if (authority is null)
            {
                authority = new SpaceAuthority { Space = space, PolicyJson = archive.Policy.Value.GetRawText() };
                db.SpaceAuthorities.Add(authority);
            }
            authority.PolicyJson = archive.Policy.Value.GetRawText();
            authority.Deleted = false;

            await db.SpaceMembers.Where(row => row.Space == space).ExecuteDeleteAsync(token);
            await db.SpaceWriters.Where(row => row.Space == space).ExecuteDeleteAsync(token);
            db.SpaceMembers.AddRange(archive.Members.Select(member => new SpaceMember
            {
                Space = space, Did = member.Did, Read = member.Read!.Value, Write = member.Write!.Value
            }));

            var ownerEntry = archive.Writers.SingleOrDefault(writer => writer.Did == did);
            var keepOwner = priorOwner is { Removed: false } && currentRepo is not null &&
                currentRepo.Rev == priorOwner.RepoRev &&
                (ownerEntry is null || string.CompareOrdinal(priorOwner.RepoRev, ownerEntry.RepoRev) > 0) &&
                archive.Writers.All(writer => writer.SpaceRev != priorOwner.SpaceRev);
            foreach (var writer in archive.Writers.Where(writer => !keepOwner || writer.Did != did))
            {
                db.SpaceWriters.Add(new SpaceWriter
                {
                    Space = space, Did = writer.Did, RepoRev = writer.RepoRev, SpaceRev = writer.SpaceRev, Digest = writer.Digest
                });
                if (string.CompareOrdinal(writer.SpaceRev, authority.Rev) > 0)
                    authority.Rev = writer.SpaceRev;
            }
            if (keepOwner)
                db.SpaceWriters.Add(priorOwner!);

            await db.SaveChangesAsync(token);
            // The roles and the index arrive with the members repo, which may be imported after this.
            if (await repo.GetLatestCommitAsync(MembersReference(), token) is not null)
                await SyncGroupIndexAsync(token, importing: true);
            if (archive.Policy.Type != AuthorityPolicy.Group || await HasMembershipsAsync(token))
                await SyncWritersAsync(space, null, token);
        }, ct);

    public Task ImportRepoAsync(SpaceReference reference, SpaceRepoArchive archive, CancellationToken ct) =>
        MutateAsync(reference, async (space, token) =>
        {
            var row = await FindActiveAsync(space, token);
            var policy = AuthorityPolicy.Parse(JsonSerializer.Deserialize<JsonElement>(row.PolicyJson));
            var publication = await PublicationWritesAsync(reference, policy, token);
            var commit = await repo.ReplaceWithinTransactionAsync(reference, archive, publication, token);
            if (commit is not null)
                await RecordWriterCoreAsync(row, did, commit.Rev, commit.Data, token);
            if (reference == MembersReference())
            {
                await SyncGroupIndexAsync(token, importing: true);
                await SyncWritersAsync(null, null, token);
            }
            else if (policy.Type != AuthorityPolicy.Group || await HasMembershipsAsync(token))
            {
                await SyncWritersAsync(space, null, token);
            }
        }, ct);
}

public sealed partial class SpaceWriterRepository
{
    public async Task ImportRepoAsync(SpaceReference reference, SpaceRepoArchive archive, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        await using var txn = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            await ReplaceWithinTransactionAsync(reference, archive, [], ct);
            await txn.CommitAsync(ct);
        }
        catch
        {
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    internal async Task<ComAtproto.Space.DefsCommit?> ReplaceWithinTransactionAsync(SpaceReference reference,
        SpaceRepoArchive archive, IReadOnlyList<SpaceWrite> publication, CancellationToken ct)
    {
        var space = reference.ToString();
        if (_db.Database.CurrentTransaction is null || archive.Commit.Space != space || archive.Commit.Repo.Value != _did)
            throw new InvalidOperationException("A matching actor, space, and transaction are required to replace a repo.");

        static bool Reserved(string collection) => collection is PolicyCollection or MemberCollection;

        var current = _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space);
        if (reference.Authority == _did)
            current = current.Where(row => row.Collection != PolicyCollection && row.Collection != MemberCollection);
        var remaining = await current.Select(row => new { row.Collection, row.Rkey, row.Cid })
            .ToDictionaryAsync(row => (row.Collection, row.Rkey), ct);
        var writes = new List<SpaceWrite>();
        foreach (var record in archive.Records.Where(record => !Reserved(record.Uri.Collection)))
        {
            var existed = remaining.Remove((record.Uri.Collection, record.Uri.Key), out var previous);
            if (!existed || previous!.Cid != record.Cid)
                writes.Add(new(record.Uri, SpaceWriteAction.Put, record.Value));
        }

        foreach (var (collection, key) in remaining.Keys)
        {
            if (!SpaceRecordUri.TryParse($"{reference}/{_did}/{collection}/{key}", out var uri))
                throw new InvalidOperationException("The stored space record path is invalid.");
            writes.Add(new(uri, SpaceWriteAction.Delete));
        }

        writes.AddRange(publication);
        if (writes.Count == 0)
        {
            var currentRev = await _db.SpaceRepos.Where(row => row.Space == space).Select(row => row.Rev).SingleOrDefaultAsync(ct);
            if (string.CompareOrdinal(currentRev, archive.Commit.Rev) >= 0)
                return null;
        }

        return await ApplyWithinTransactionAsync(reference, writes, ct, importRevision: archive.Commit.Rev);
    }
}
