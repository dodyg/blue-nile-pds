using BlueNilePds.Core.CID;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Repo.Sync;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Repo;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Host.Services;
using CarpaNet;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Middleware;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using PeterO.Cbor;
using BlueNilePds.Core.Repo;
using BlueNilePds.Core.Repo.MST;
using BlueNilePds.Host;
using BlueNilePds.Pds.Xrpc;
using Cid = BlueNilePds.Core.CID.Cid;

namespace BlueNilePds.Endpoints.Xrpc.Com.Atproto.Repo;

public static class ImportRepoEndpoints
{
    public static RouteGroupBuilder MapImportRepoEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.repo.importRepo", HandleAsync)
            .RequireRateLimiting(RateLimitExtensions.RepoImport)
            .WithMetadata(new AccessFullAttribute());
        return group;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        ActorRepositoryProvider actorRepositoryProvider,
        AccountRepository accountRepository,
        WriteSnapshotCache writeSnapshotCache,
        ServerEnvironment env,
        ILogger<Program> logger)
    {
        if (!env.PDS_ACCEPTING_REPO_IMPORTS)
        {
            throw new XRPCError(new InvalidRequestErrorDetail("Repo imports are not accepted"));
        }

        if (context.Request.ContentLength > env.PDS_MAX_REPO_IMPORT_SIZE)
        {
            throw new XRPCError(new InvalidRequestErrorDetail("Repo import exceeds maximum size"));
        }

        // The standard request has no such header. It names the caller's own repo.
        var did = context.Request.Headers["x-atproto-did"].FirstOrDefault() ?? context.GetAuthOutput().AccessCredentials.Did;

        if (!did.StartsWith("did:"))
            throw new XRPCError(new InvalidRequestErrorDetail("Invalid DID format"));

        if (did != context.GetAuthOutput().AccessCredentials.Did)
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("Forbidden", "A repo can only be imported by its own account"));

        if (!actorRepositoryProvider.Exists(did))
            throw new XRPCError(new InvalidRequestErrorDetail("Repo not found for DID"));

        await CheckAccountAsync(did, accountRepository);

        // 1. Read the CAR, and check that each block matches its CID and that the root commit is there
        var (header, blockMap) = await ReadCarAsync(context, env.PDS_MAX_REPO_IMPORT_SIZE);
        if (header.Roots.Count != 1)
            throw new XRPCError(new InvalidRequestErrorDetail($"CAR file must have exactly 1 root, got {header.Roots.Count}"));

        var rootCid = header.Roots[0];
        if (!blockMap.Has(rootCid))
            throw new XRPCError(new InvalidRequestErrorDetail("Root commit block not found in CAR"));

        // Parse commit
        Commit commit;
        try
        {
            var commitObj = CBORObject.DecodeFromBytes(blockMap.Get(rootCid)!);
            commit = Commit.FromCborObject(commitObj);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to parse commit block");
            throw new XRPCError(new InvalidRequestErrorDetail("Invalid commit block"));
        }

        if (commit.Did != did)
            throw new XRPCError(new InvalidRequestErrorDetail("The CAR holds another account's repo"));

        if (!IsPastRevision(commit.Rev))
            throw new XRPCError(new InvalidRequestErrorDetail("The commit's rev must be a TID that isn't in the future"));

        // 2. Load MST and verify structural validity
        var reachable = new HashSet<string>(StringComparer.Ordinal) { rootCid.ToString() };
        var leaves = new List<Leaf>();
        var memStorage = new MemoryBlockStore(blockMap);
        var mst = MST.Load(memStorage, commit.Data);
        try
        {
            var allNodes = await mst.AllNodesAsync(blockMap.Size, context.RequestAborted);
            // Verify all referenced CIDs are present
            foreach (var node in allNodes)
            {
                if (node is MST tree)
                {
                    if (!blockMap.Has(tree.Pointer))
                    {
                        throw new XRPCError(new InvalidRequestErrorDetail($"Missing MST block: {tree.Pointer}"));
                    }
                    reachable.Add(tree.Pointer.ToString());
                }
                else if (node is Leaf leaf)
                {
                    var path = leaf.Key.Split('/');
                    if (path.Length != 2 || !SpaceReference.IsNsid(path[0]) || !SpaceReference.IsKey(path[1]))
                        throw new XRPCError(new InvalidRequestErrorDetail($"Invalid record path: {leaf.Key}"));
                    SpaceWriterRepository.AssertUserCollection(path[0]);
                    if (!blockMap.Has(leaf.Value))
                    {
                        throw new XRPCError(new InvalidRequestErrorDetail($"Missing leaf block: {leaf.Value}"));
                    }
                    reachable.Add(leaf.Value.ToString());
                    leaves.Add(leaf);
                }
            }
        }
        catch (MissingBlockException ex)
        {
            throw new XRPCError(new InvalidRequestErrorDetail($"Missing block in MST: {ex.Cid}"));
        }
        catch (Exception ex) when (ex is not (XRPCError or OperationCanceledException))
        {
            throw new XRPCError(new InvalidRequestErrorDetail($"Invalid repo structure: {ex.Message}"));
        }

        // 3. Put the imported repo in place of the current one
        using var repoLock = await actorRepositoryProvider.LockRepoAsync(did, context.RequestAborted);
        // The account may have changed while this waited its turn.
        await CheckAccountAsync(did, accountRepository);
        await using var actorStore = actorRepositoryProvider.Open(did);
        await actorStore.TransactRepoAsync(async repo =>
        {
            await ReplaceAsync(repo, did, commit.Rev, blockMap, reachable, leaves);
            await repo.Repo.Storage.UpdateRootAsync(rootCid, commit.Rev);
            return true;
        });
        await accountRepository.UpdateRepoRootAsync(did, rootCid, commit.Rev);
        writeSnapshotCache.InvalidateForDid(did);

        logger.LogInformation("Imported repo {Did} with root {RootCid}, {BlockCount} blocks", did, rootCid, reachable.Count);
        return Results.Ok(new { success = true });
    }

    // On its own, so that the file is let go of once its blocks are read.
    private static async Task<(CarHeader Header, BlockMap Blocks)> ReadCarAsync(HttpContext context, long max)
    {
        var bodyLimit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = max;

        using var body = new MemoryStream((int)Math.Min(context.Request.ContentLength ?? 0, Array.MaxLength));
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);
        if (body.Length == 0)
            throw new XRPCError(new InvalidRequestErrorDetail("Empty CAR file"));
        if (body.Length > max)
            throw new XRPCError(new InvalidRequestErrorDetail("Repo import exceeds maximum size"));

        var carBytes = body.GetBuffer();
        if (carBytes.Length != body.Length)
            carBytes = body.ToArray();
        try
        {
            var (header, blocks) = Consumer.ParseCar(carBytes);
            await Consumer.VerifyIncomingCarBlocksAsync(blocks);
            var map = new BlockMap();
            foreach (var block in blocks)
                map.Set(block.Cid, block.Bytes);
            return (header, map);
        }
        catch (Exception ex) when (ex is RepoException or CIDException or CBORException or InvalidOperationException or ArgumentException)
        {
            throw new XRPCError(new InvalidRequestErrorDetail($"Invalid CAR file: {ex.Message}"));
        }
    }

    // An import brings in commits that no relay was told about, so it is for an account that is moving here and not yet active.
    private static async Task CheckAccountAsync(string did, AccountRepository accounts)
    {
        switch (await accounts.GetAccountStatusAsync(did))
        {
            case AccountStore.AccountStatus.Deactivated:
                return;
            case AccountStore.AccountStatus.Active:
                throw new XRPCError(new InvalidRequestErrorDetail("Deactivate the account before importing a repo"));
            case AccountStore.AccountStatus.Takendown:
                throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountTakenDown", "Account has been taken down"));
            case AccountStore.AccountStatus.Suspended:
                throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountSuspended", "Account has been suspended"));
            default:
                throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountNotFound", "Account not found"));
        }
    }

    // Relays allow a clock to be five minutes ahead.
    private static bool IsPastRevision(string rev) =>
        rev.Length == TID.TID_LEN && "234567abcdefghij".Contains(rev[0]) && rev.All("234567abcdefghijklmnopqrstuvwxyz".Contains) &&
        new TID(rev).GetTimestamp() <= DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds() * 1000;

    private static async Task ReplaceAsync(ActorRepository repo, string did, string rev, BlockMap blocks, HashSet<string> reachable, List<Leaf> leaves)
    {
        var db = repo.Repo.Blob.Db;
        var stored = await db.RepoBlocks.Select(block => block.Cid).ToHashSetAsync();
        foreach (var batch in reachable.Except(stored).Chunk(500))
        {
            db.RepoBlocks.AddRange(batch.Select(cid =>
            {
                var bytes = blocks.Get(Cid.FromString(cid))!;
                return new RepoBlock { Cid = cid, RepoRev = rev, Size = bytes.Length, Content = bytes };
            }));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        foreach (var batch in stored.Except(reachable).Chunk(500))
            await db.RepoBlocks.Where(block => batch.Contains(block.Cid)).ExecuteDeleteAsync();

        var indexed = await db.Records.AsNoTracking().ToDictionaryAsync(record => record.Uri, record => record.Cid);
        foreach (var leaf in leaves)
        {
            var path = leaf.Key.Split('/');
            var uri = ATUri.Create(did, path[0], path[1]);
            var known = indexed.Remove(uri.ToString(), out var previous);
            if (known && previous == leaf.Value.ToString())
                continue;

            var action = WriteOpAction.Create;
            if (known)
                action = WriteOpAction.Update;
            var record = CBORObject.DecodeFromBytes(blocks.Get(leaf.Value)!);
            await repo.Record.IndexRecordAsync(uri, leaf.Value, record, action, rev, null);
            await ReplaceBlobsAsync(repo, uri.ToString(), record);
            db.ChangeTracker.Clear();
        }

        foreach (var uri in indexed.Keys)
        {
            await repo.Record.DeleteRecordAsync(new ATUri(uri));
            await db.RecordBlobs.Where(link => link.RecordUri == uri).ExecuteDeleteAsync();
        }
    }

    // A blob that isn't here yet is listed as missing, and kept once it is uploaded.
    private static async Task ReplaceBlobsAsync(ActorRepository repo, string uri, CBORObject record)
    {
        var db = repo.Repo.Blob.Db;
        await db.RecordBlobs.Where(link => link.RecordUri == uri).ExecuteDeleteAsync();
        var cids = Prepare.ExtractBlobReferences(DagCborJson.ToJsonElement(record)).Select(blob => blob.Cid.ToString()).Distinct().ToArray();
        if (cids.Length == 0)
            return;

        db.RecordBlobs.AddRange(cids.Select(cid => new RecordBlob { RecordUri = uri, BlobCid = cid }));
        foreach (var blob in await db.Blobs.Where(blob => cids.Contains(blob.Cid) && blob.Status == BlobStatus.Temporary).ToListAsync())
        {
            await repo.Repo.Blob.BlobStore.MakePermanentAsync(blob.TempKey!, Cid.FromString(blob.Cid));
            blob.Status = BlobStatus.Permanent;
        }
        await db.SaveChangesAsync();
    }
}
