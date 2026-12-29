using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.Xrpc;
using ComAtproto.Space;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed record SpaceOpCursor(string Rev, int Index);
public sealed record SpaceOpEntry(SpaceRepoOp Operation, byte[]? Content);
public sealed record SpaceOpPage(DefsCommit Commit, IReadOnlyList<SpaceOpEntry> Entries);

public sealed partial class SpaceWriterRepository
{
    private const int RetainedOperations = 10_000;

    public Task<bool> IsCredentialRevokedAsync(SpaceReference reference, string credentialId, long now, CancellationToken ct)
    {
        var space = reference.ToString();
        return _db.SpaceCredentialRevocations.AnyAsync(row => row.Space == space && row.CredentialId == credentialId && row.Expires > now, ct);
    }

    public async Task ClearRecordsAsync(SpaceReference reference, Action<string> authorizeDelete, CancellationToken ct, Func<Task>? checkAccount = null)
    {
        if (_db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Clearing a space requires a clean actor context.");

        _db.ChangeTracker.Clear();
        var space = reference.ToString();
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            if (checkAccount is not null)
                await checkAccount();
            if (HoldsGroup(reference) && await IsGroupSpaceAsync(reference, ct))
                throw Error("InvalidRequest", "A group's meta and members spaces cannot be cleared.");

            var repo = await _db.SpaceRepos.FindAsync([space], ct);
            if (repo is null)
                return;

            var records = _db.SpaceRecords.Where(row => row.Space == space);
            var removed = reference.Authority == _did
                ? records.Where(row => row.Collection != PolicyCollection && row.Collection != MemberCollection)
                : records;
            var collections = await removed.Select(row => row.Collection).Distinct().ToArrayAsync(ct);
            foreach (var collection in collections)
                authorizeDelete(collection);

            var links = _db.SpaceRecordBlobs.Where(row => row.Space == space);
            if (reference.Authority == _did)
                links = links.Where(row => row.Collection != PolicyCollection && row.Collection != MemberCollection);
            await links.ExecuteDeleteAsync(ct);
            if (await removed.ExecuteDeleteAsync(ct) == 0)
                return;

            await _db.SpaceRepoOps.Where(row => row.Space == space).ExecuteDeleteAsync(ct);
            var hash = new SpaceSetHash(null);
            await foreach (var kept in records.Select(row => new { row.Collection, row.Rkey, row.Cid }).AsAsyncEnumerable().WithCancellation(ct))
                hash.Apply(kept.Collection, kept.Rkey, kept.Cid, remove: false);

            repo.Rev = TID.NextStr(repo.Rev);
            repo.HashState = hash.GetState();
            _db.SpaceWriterNotifications.Add(new SpaceWriterNotification { Space = space, Rev = repo.Rev, Digest = hash.GetDigest() });
            await _db.SaveChangesAsync(ct);
            if (reference.Authority == _did && collections.Contains(GroupRecords.Label) && GroupAccessChanged is { } changed)
                await changed(null, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    public Task<List<SpaceRecord>> ListRecordsAsync(SpaceReference reference, string? collection, SpaceRecordUri? cursor,
        int limit, bool excludeValues, CancellationToken ct)
    {
        var space = reference.ToString();
        var records = _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space);
        if (collection is not null)
            records = records.Where(row => row.Collection == collection);
        if (cursor is not null)
        {
            var path = cursor.Collection + "/" + cursor.Key;
            records = records.Where(row => string.Compare(row.Collection + "/" + row.Rkey, path) > 0);
        }

        var page = records.OrderBy(row => row.Collection + "/" + row.Rkey).Take(limit);
        if (excludeValues)
            page = page.Select(row => new SpaceRecord
                { Space = row.Space, Collection = row.Collection, Rkey = row.Rkey, Cid = row.Cid, Rev = row.Rev, Content = Array.Empty<byte>() });

        return page.ToListAsync(ct);
    }

    public Task<SpaceOpPage> ListRepoOpsAsync(SpaceReference reference, string? since, SpaceOpCursor? cursor,
        int limit, bool excludeValues, CancellationToken ct) =>
        ReadSnapshotAsync(reference, async commit =>
        {
            var space = reference.ToString();
            var ops = _db.SpaceRepoOps.AsNoTracking().Where(row => row.Space == space);
            if (since is not null)
                ops = ops.Where(row => string.Compare(row.Rev, since) > 0);
            if (cursor is not null)
                ops = ops.Where(row => string.Compare(row.Rev, cursor.Rev) > 0 || (row.Rev == cursor.Rev && row.Index > cursor.Index));

            var page = ops.OrderBy(row => row.Rev).ThenBy(row => row.Index).Take(limit);
            var entries = excludeValues
                ? await page.Select(op => new SpaceOpEntry(op, null)).ToListAsync(ct)
                : await (from op in page
                         join record in _db.SpaceRecords.AsNoTracking()
                             on new { op.Space, op.Collection, op.Rkey, op.Cid }
                             equals new { record.Space, record.Collection, record.Rkey, Cid = (string?)record.Cid } into matches
                         from record in matches.DefaultIfEmpty()
                         orderby op.Rev, op.Index
                         select new SpaceOpEntry(op, record.Content)).ToListAsync(ct);
            return new SpaceOpPage(commit, entries);
        }, ct);

    public Task WriteSnapshotAsync(SpaceReference reference, Func<DefsCommit, IAsyncEnumerable<SpaceRecord>, Task> write, CancellationToken ct) =>
        ReadSnapshotAsync(reference, async commit =>
        {
            var space = reference.ToString();
            var records = _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space)
                .OrderBy(row => row.Collection + "/" + row.Rkey);
            await write(commit, records.AsAsyncEnumerable());
            return true;
        }, ct);

    private async Task<TResult> ReadSnapshotAsync<TResult>(SpaceReference reference, Func<DefsCommit, Task<TResult>> read,
        CancellationToken ct)
    {
        await _db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = (SqliteConnection)_db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: true);
            await using var enlisted = await _db.Database.UseTransactionAsync(transaction, ct);
            var commit = await GetLatestCommitAsync(reference, ct) ??
                throw Error("RepoNotFound", "The space repo was not found.");
            return await read(commit);
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }

    private async Task AssertHostedSpaceAsync(SpaceReference reference, CancellationToken ct)
    {
        if (reference.Authority != _did)
            return;

        var space = reference.ToString();
        if (!await _db.SpaceAuthorities.AnyAsync(row => row.Space == space && !row.Deleted, ct))
            throw Error("SpaceNotFound", "The space was not found.");
    }

    private async Task TrimHistoryAsync(string space, string currentRev, CancellationToken ct)
    {
        var ops = _db.SpaceRepoOps.Where(row => row.Space == space);
        var oldestRetainedRev = await ops.OrderByDescending(row => row.Rev).ThenByDescending(row => row.Index)
            .Skip(RetainedOperations - 1).Select(row => row.Rev).FirstOrDefaultAsync(ct);
        if (oldestRetainedRev is not null && oldestRetainedRev != currentRev)
            await ops.Where(row => string.Compare(row.Rev, oldestRetainedRev) < 0).ExecuteDeleteAsync(ct);
    }
}
