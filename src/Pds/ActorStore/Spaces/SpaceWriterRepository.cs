using System.Text.Json;
using BlueNilePds.Core.CID;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Repo;
using BlueNilePds.Pds.Xrpc;
using ComAtproto.Space;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public enum SpaceWriteAction
{
    Create,
    Update,
    Put,
    Delete,
}

public sealed record SpaceWrite(SpaceRecordUri Uri, SpaceWriteAction Action, JsonElement? Value = null);

/// <summary>Persists one actor's repos. The caller authorizes the space operation before accessing this store.</summary>
public sealed partial class SpaceWriterRepository
{
    private const int MaxRecordSize = 1024 * 1024;
    private readonly ActorStoreDb _db;
    private readonly string _did;
    private readonly BlobTransactor _blobs;

    internal SpaceWriterRepository(ActorStoreDb db, string did, BlobTransactor blobs)
    {
        _db = db;
        _did = did;
        _blobs = blobs;
    }

    public Task<DefsCommit> ApplyWritesAsync(SpaceReference reference, IReadOnlyList<SpaceWrite> writes,
        CancellationToken cancellationToken = default) =>
        ApplyUserWritesAsync(reference, writes, requireHostedSpace: false, null, cancellationToken);

    public async Task<DefsCommit> ApplyUserWritesAsync(SpaceReference reference, IReadOnlyList<SpaceWrite> writes,
        bool requireHostedSpace, Action<SpaceWrite>? authorize, CancellationToken cancellationToken, string? groupMember = null, Func<Task>? checkAccount = null)
    {
        if (writes.Count == 0)
            throw new XRPCError(new InvalidRequestErrorDetail("Expected one or more space writes."));
        foreach (var write in writes)
            AssertUserCollection(write.Uri.Collection);

        return await TransactAsync(async () =>
        {
            // The account may have been closed while this write waited its turn.
            if (checkAccount is not null)
                await checkAccount();
            if (requireHostedSpace)
                await AssertHostedSpaceAsync(reference, cancellationToken);
            if (groupMember is not null)
            {
                var member = await RequireGroupMemberAsync(groupMember, reference, cancellationToken);
                await CheckMemberWritesAsync(member, writes, cancellationToken);
                authorize = RequireMember(member, authorize);
            }
            if (reference.Authority == _did)
                return await ApplyGroupWritesAsync(reference, writes, authorize, cancellationToken, groupMember);
            return await ApplyWithinTransactionAsync(reference, writes, cancellationToken, authorize);
        }, cancellationToken);
    }

    private static Action<SpaceWrite> RequireMember(GroupMember member, Action<SpaceWrite>? authorize) => write =>
    {
        authorize?.Invoke(write);
        var action = write.Action switch
        {
            SpaceWriteAction.Create => SpaceAction.Create,
            SpaceWriteAction.Update => SpaceAction.Update,
            _ => SpaceAction.Delete
        };
        if (!member.MayWrite(write.Uri.Space, action, write.Uri.Collection))
            throw GroupMember.Refuse("Forbidden", $"Your roles don't let you {action.ToString().ToLowerInvariant()} {write.Uri.Collection} here as the group.");
    };

    private async Task<T> TransactAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        if (_db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Space writes require a clean actor context.");

        _db.ChangeTracker.Clear();
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await work();
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    public const string PolicyCollection = "com.atproto.space.policy";
    public const string MemberCollection = "com.atproto.memberspace.member";

    public static void AssertUserCollection(string collection)
    {
        if (collection is PolicyCollection or MemberCollection)
            throw new XRPCError(new InvalidRequestErrorDetail("Only the space authority service can publish policy and membership records."));
    }

    internal async Task<DefsCommit> ApplyWithinTransactionAsync(SpaceReference reference, IReadOnlyList<SpaceWrite> writes,
        CancellationToken cancellationToken, Action<SpaceWrite>? authorize = null, string? importRevision = null)
    {
        if (_db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A space write requires an active transaction.");

        var space = reference.ToString();
        var repo = await _db.SpaceRepos.FindAsync([space], cancellationToken);
        var baseline = repo?.Rev;
        if (string.CompareOrdinal(importRevision, baseline) > 0)
            baseline = importRevision;
        var rev = TID.NextStr(baseline);
        var hash = new SpaceSetHash(repo?.HashState);
        var temporaryBlobs = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < writes.Count; index++)
            await ApplyWriteAsync(reference, rev, index, hash, writes[index], temporaryBlobs, authorize, importRevision is not null, cancellationToken);

        foreach (var cid in temporaryBlobs)
        {
            if (await _db.SpaceRecordBlobs.AnyAsync(blob => blob.Space == space && blob.BlobCid == cid, cancellationToken))
            {
                var blob = await _db.Blobs.FindAsync([cid], cancellationToken);
                await _blobs.BlobStore.MakePermanentAsync(blob!.TempKey!, Cid.FromString(cid));
                blob.Status = BlobStatus.Permanent;
            }
        }

        if (repo is null)
            _db.SpaceRepos.Add(new SpaceRepo { Space = space, Rev = rev, HashState = hash.GetState() });
        else
        {
            repo.Rev = rev;
            repo.HashState = hash.GetState();
        }

        if (importRevision is not null)
        {
            await _db.SpaceRepoOps.Where(row => row.Space == space).ExecuteDeleteAsync(cancellationToken);
            await _db.SpaceWriterNotifications.Where(row => row.Space == space).ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            await TrimHistoryAsync(space, rev, cancellationToken);
        }
        var digest = hash.GetDigest();
        _db.SpaceWriterNotifications.Add(new SpaceWriterNotification { Space = space, Rev = rev, Digest = digest });
        await _db.SaveChangesAsync(cancellationToken);
        return new DefsCommit { Space = space, Repo = _did, Rev = rev, Data = digest, Ver = 1 };
    }

    public Task<SpaceRecord?> GetRecordAsync(SpaceRecordUri uri, CancellationToken cancellationToken = default)
    {
        if (uri.Author != _did)
            throw new ArgumentException("The URI must name this actor.", nameof(uri));

        var space = uri.Space.ToString();
        return _db.SpaceRecords.AsNoTracking().SingleOrDefaultAsync(
            row => row.Space == space && row.Collection == uri.Collection && row.Rkey == uri.Key, cancellationToken);
    }

    public Task<Blob?> GetBlobAsync(SpaceReference reference, Cid cid, CancellationToken cancellationToken = default)
    {
        var space = reference.ToString();
        var key = cid.ToString();
        return _db.Blobs.AsNoTracking().SingleOrDefaultAsync(blob =>
            blob.Cid == key && blob.Status == BlobStatus.Permanent &&
            string.IsNullOrEmpty(blob.TakedownRef) &&
            _db.SpaceRecordBlobs.Any(link => link.Space == space && link.BlobCid == key), cancellationToken);
    }

    public Task<List<string>> ListBlobsAsync(SpaceReference reference, string? cursor, int limit,
        CancellationToken cancellationToken = default)
    {
        var space = reference.ToString();
        var cids = _db.Blobs.Where(blob => blob.Status == BlobStatus.Permanent &&
            string.IsNullOrEmpty(blob.TakedownRef) &&
            _db.SpaceRecordBlobs.Any(link => link.Space == space && link.BlobCid == blob.Cid)).Select(blob => blob.Cid);
        if (!string.IsNullOrEmpty(cursor))
            cids = cids.Where(cid => string.Compare(cid, cursor) > 0);

        return cids.OrderBy(cid => cid).Take(limit).ToListAsync(cancellationToken);
    }

    public async Task<DefsCommit?> GetLatestCommitAsync(SpaceReference reference, CancellationToken cancellationToken = default)
    {
        var space = reference.ToString();
        var row = await _db.SpaceRepos.AsNoTracking().SingleOrDefaultAsync(repo => repo.Space == space, cancellationToken);
        return row is null
            ? null
            : new DefsCommit { Space = space, Repo = _did, Rev = row.Rev, Data = new SpaceSetHash(row.HashState).GetDigest(), Ver = 1 };
    }

    private async Task ApplyWriteAsync(SpaceReference reference, string rev, int index, SpaceSetHash hash,
        SpaceWrite write, HashSet<string> temporaryBlobs, Action<SpaceWrite>? authorize, bool importing, CancellationToken cancellationToken)
    {
        var (uri, action, value) = write;
        if (uri.Space != reference || uri.Author != _did || !Enum.IsDefined(action))
            throw new XRPCError(new InvalidRequestErrorDetail("The write must target this actor and space."));

        var space = reference.ToString();
        var collection = uri.Collection;
        var key = uri.Key;
        var previous = await _db.SpaceRecords.FindAsync([space, collection, key], cancellationToken);
        var previousCid = previous?.Cid;
        if (action == SpaceWriteAction.Put)
            action = previous is null ? SpaceWriteAction.Create : SpaceWriteAction.Update;
        authorize?.Invoke(write with { Action = action });
        if (previous is not null && action == SpaceWriteAction.Create)
            throw new XRPCError(new InvalidRequestErrorDetail("RecordAlreadyExists", "The space record already exists."));
        if (previous is null && action is SpaceWriteAction.Update or SpaceWriteAction.Delete)
            throw new XRPCError(new InvalidRequestErrorDetail("RecordNotFound", "The space record does not exist."));

        if (previousCid is not null)
            hash.Apply(collection, key, previousCid, remove: true);

        string? cid = null;
        if (action == SpaceWriteAction.Delete)
        {
            await _db.SpaceRecordBlobs.Where(blob => blob.Space == space && blob.Collection == collection && blob.Rkey == key)
                .ExecuteDeleteAsync(cancellationToken);
            _db.SpaceRecords.Remove(previous!);
        }
        else
        {
            if (value is not { ValueKind: JsonValueKind.Object } record)
                throw new XRPCError(new InvalidRequestErrorDetail("A space record must be an object."));

            var bytes = Prepare.EncodeRecord(record);
            if (bytes.Length > MaxRecordSize)
                throw new XRPCError(new InvalidRequestErrorDetail("A space record cannot exceed 1 MiB."));

            cid = Prepare.CidForBytes(bytes).ToString();
            var blobCids = Prepare.ExtractBlobReferences(record).Select(blob => blob.Cid.ToString()).ToHashSet();
            var refs = _db.SpaceRecordBlobs.Where(blob => blob.Space == space && blob.Collection == collection && blob.Rkey == key);
            await refs.Where(blob => !blobCids.Contains(blob.BlobCid)).ExecuteDeleteAsync(cancellationToken);
            blobCids.ExceptWith(await refs.Select(blob => blob.BlobCid).ToListAsync(cancellationToken));

            foreach (var blobCid in blobCids)
            {
                var blob = await _db.Blobs.FindAsync([blobCid], cancellationToken);
                if (!importing && (blob is null || blob.Status == BlobStatus.GarbageCollected || !string.IsNullOrEmpty(blob.TakedownRef)))
                    throw new XRPCError(new InvalidRequestErrorDetail("The space record references an unavailable blob."));

                if (blob is { Status: BlobStatus.Temporary } && string.IsNullOrEmpty(blob.TakedownRef))
                    temporaryBlobs.Add(blobCid);

                _db.SpaceRecordBlobs.Add(new SpaceRecordBlob { Space = space, Collection = collection, Rkey = key, BlobCid = blobCid });
            }

            if (previous is null)
                _db.SpaceRecords.Add(new SpaceRecord { Space = space, Collection = collection, Rkey = key, Cid = cid, Content = bytes, Rev = rev });
            else
            {
                previous.Cid = cid;
                previous.Content = bytes;
                previous.Rev = rev;
            }

            hash.Apply(collection, key, cid, remove: false);
        }

        if (!importing)
            _db.SpaceRepoOps.Add(new SpaceRepoOp
            {
                Space = space, Rev = rev, Index = index, Collection = collection, Rkey = key, PreviousCid = previousCid, Cid = cid
            });
        await _db.SaveChangesAsync(cancellationToken);
        // The next operation must work from SQLite, including cascaded blob reference deletes.
        foreach (var entry in _db.ChangeTracker.Entries<SpaceRecordBlob>().ToArray())
            entry.State = EntityState.Detached;
    }
}
