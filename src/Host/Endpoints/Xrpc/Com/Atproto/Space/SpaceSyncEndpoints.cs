using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlueNilePds.Core.CID;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Services;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.BlobStore;
using PeterO.Cbor;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Space;

public static class SpaceSyncEndpoints
{
    public static RouteGroupBuilder MapSpaceSyncEndpoints(this RouteGroupBuilder group)
    {
        var sync = group.MapGroup("").WithMetadata(new SpaceReadAccess());
        sync.MapGet("com.atproto.space.getRecord", GetRecordAsync);
        sync.MapGet("com.atproto.space.listRecords", ListRecordsAsync);
        sync.MapGet("com.atproto.space.getLatestCommit", GetCommitAsync);
        sync.MapGet("com.atproto.space.listRepoOps", ListOpsAsync);
        sync.MapGet("com.atproto.space.getBlob", GetBlobAsync).WithMetadata(new SpaceReadAccess(true));
        sync.MapGet("com.atproto.space.listBlobs", ListBlobsAsync).WithMetadata(new SpaceReadAccess(true));
        sync.MapGet("com.atproto.space.getRepo", GetRepoAsync).WithMetadata(new SpaceReadAccess(true));
        return group;
    }

    private static async Task<IResult> GetRecordAsync(string space, string repo, string collection, string rkey,
        HttpContext context, SpaceSyncAccess access, CancellationToken ct)
    {
        var reference = Target(space, repo);
        if (!SpaceRecordUri.TryParse($"{reference}/{repo}/{collection}/{rkey}", out var uri))
            throw Error("InvalidRequest", "Expected a valid collection and record key.");

        var read = await access.OpenAsync(context, reference, repo, ct);
        await using var actor = read.Actor;
        var record = await actor.Spaces.GetRecordAsync(uri, ct) ?? throw Error("RecordNotFound", "The record was not found.");
        await access.SetMacAsync(context, repo, read.Credential,
            (header, key) => SpaceResponseMacFactory.CreateRecord(header, key, uri, Cid.FromString(record.Cid)), ct);
        return Results.Json(new { uri = uri.ToString(), cid = record.Cid, value = Decode(record.Content) }, SpaceWireJson.Options);
    }

    private static async Task<IResult> ListRecordsAsync(string space, string repo, HttpContext context, SpaceSyncAccess access,
        CancellationToken ct, string? collection, string? cursor, int limit = 50, bool excludeValues = false)
    {
        var reference = Target(space, repo);
        ValidateLimit(limit);
        if (collection is not null && !SpaceReference.IsNsid(collection))
            throw Error("InvalidRequest", "Expected a collection NSID.");

        SpaceRecordUri? after = null;
        if (cursor is not null && (!SpaceRecordUri.TryParse(cursor, out after) || after.Space != reference ||
            after.Author != repo || (collection is not null && after.Collection != collection)))
            throw Error("InvalidCursor", "The cursor must refer to a record in the requested space repo.");

        var read = await access.OpenAsync(context, reference, repo, ct);
        await using var actor = read.Actor;
        var page = await actor.Spaces.ListRecordsAsync(reference, collection, after, limit, excludeValues, ct);
        var values = page.Select(row => new ListedRecord(row.Collection, row.Rkey, row.Cid,
            excludeValues ? null : Decode(row.Content))).ToArray();
        var next = page.Count == limit ? $"{reference}/{repo}/{page[^1].Collection}/{page[^1].Rkey}" : null;
        return Results.Json(new RecordsPage(values, next), SpaceWireJson.Options);
    }

    private static async Task<IResult> GetCommitAsync(string space, string repo, HttpContext context, SpaceSyncAccess access,
        CancellationToken ct)
    {
        var reference = Target(space, repo);
        var read = await access.OpenAsync(context, reference, repo, ct);
        await using var actor = read.Actor;
        var commit = await actor.Spaces.GetLatestCommitAsync(reference, ct)
            ?? throw Error("RepoNotFound", "The space repo was not found.");
        await access.SetMacAsync(context, repo, read.Credential,
            (header, key) => SpaceResponseMacFactory.CreateCommit(header, key, commit), ct);
        return Results.Json(new { commit }, SpaceWireJson.Options);
    }

    private static async Task<IResult> ListOpsAsync(string space, string repo, HttpContext context, SpaceSyncAccess access,
        CancellationToken ct, string? since, string? cursor, int limit = 100, bool excludeValues = false)
    {
        var reference = Target(space, repo);
        ValidateLimit(limit);
        if (since is not null && !IsRevision(since))
            throw Error("InvalidRequest", "Expected a revision for since.");

        SpaceOpCursor? after = null;
        if (cursor is not null)
        {
            var parts = cursor.Split('/', 3);
            if (parts.Length != 2 || !IsRevision(parts[0]) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                throw Error("InvalidCursor", "Expected a revision and operation index.");
            after = new(parts[0], index);
        }

        var read = await access.OpenAsync(context, reference, repo, ct);
        await using var actor = read.Actor;
        var page = await actor.Spaces.ListRepoOpsAsync(reference, since, after, limit, excludeValues, ct);
        await access.SetMacAsync(context, repo, read.Credential,
            (header, key) => SpaceResponseMacFactory.CreateCommit(header, key, page.Commit), ct);
        var values = page.Entries.Select(entry => new ListedOperation(entry.Operation.Rev, entry.Operation.Collection,
            entry.Operation.Rkey, entry.Operation.Cid, entry.Operation.PreviousCid,
            entry.Content is null ? null : Decode(entry.Content))).ToArray();
        var last = page.Entries.Count == limit ? page.Entries[^1].Operation : null;
        var next = last is null ? null : FormattableString.Invariant($"{last.Rev}/{last.Index}");
        return Results.Json(new OpsPage(values, page.Commit, next), SpaceWireJson.Options);
    }

    private static async Task<IResult> ListBlobsAsync(string space, string repo, HttpContext context, SpaceSyncAccess access,
        CancellationToken ct, string? cursor, int limit = 500)
    {
        var reference = Target(space, repo);
        ValidateLimit(limit);
        if (cursor is not null)
            _ = ParseCid(cursor, "InvalidCursor");

        var read = await access.OpenAsync(context, reference, repo, ct);
        await using var actor = read.Actor;
        var cids = await actor.Spaces.ListBlobsAsync(reference, cursor, limit, ct);
        return Results.Json(new BlobsPage(cids, cids.Count == limit ? cids[^1] : null), SpaceWireJson.Options);
    }

    private static async Task GetBlobAsync(string space, string repo, string cid, HttpContext context, SpaceSyncAccess access,
        CancellationToken ct)
    {
        var reference = Target(space, repo);
        var id = ParseCid(cid, "InvalidRequest");
        var read = await access.OpenAsync(context, reference, repo, ct);
        await using var actor = read.Actor;
        var blob = await actor.Spaces.GetBlobAsync(reference, id, ct) ?? throw Error("BlobNotFound", "The blob was not found.");
        Stream bytes;
        try
        {
            bytes = await actor.Repo.Blob.BlobStore.GetStreamAsync(id);
        }
        catch (BlobNotFoundException)
        {
            throw Error("BlobNotFound", "The blob was not found.");
        }

        await using var stream = bytes;
        context.Response.ContentLength = blob.Size;
        context.Response.ContentType = string.IsNullOrWhiteSpace(blob.MimeType) ? "application/octet-stream" : blob.MimeType;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"{id}\"";
        await stream.CopyToAsync(context.Response.Body, ct);
    }

    private static async Task GetRepoAsync(string space, string repo, HttpContext context, SpaceSyncAccess access,
        CancellationToken ct)
    {
        var reference = Target(space, repo);
        var read = await access.OpenAsync(context, reference, repo, ct);
        await using var actor = read.Actor;
        await actor.Spaces.WriteSnapshotAsync(reference, async (commit, records) =>
        {
            await access.SetMacAsync(context, repo, read.Credential,
                (header, key) => SpaceResponseMacFactory.CreateCommit(header, key, commit), ct);
            context.Response.ContentType = SpaceRepoStar.MediaType;
            await SpaceRepoStar.WriteAsync(context.Response.Body, commit, ArchiveRecordsAsync(records, ct), ct);
        }, ct);
    }

    private static async IAsyncEnumerable<(string Collection, string Key, byte[] Content)> ArchiveRecordsAsync(
        IAsyncEnumerable<SpaceRecord> records, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var row in records.WithCancellation(ct))
            yield return (row.Collection, row.Rkey, row.Content);
    }

    private static SpaceReference Target(string space, string repo) =>
        SpaceReference.TryParse(space, out var reference) && IsDid(repo) ? reference :
            throw Error("InvalidRequest", "Expected a space reference and repo DID.");

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > 1000)
            throw Error("InvalidRequest", "Expected a limit from 1 through 1000.");
    }

    private static bool IsRevision(string value) => value.Length == TID.TID_LEN &&
        value.All(c => c is >= '2' and <= '7' or >= 'a' and <= 'z');

    private static Cid ParseCid(string cid, string error)
    {
        try
        {
            return Cid.FromString(cid);
        }
        catch (Exception e) when (e is CIDException or ArgumentException or FormatException or InvalidOperationException)
        {
            throw Error(error, "Expected a valid CID.");
        }
    }

    private static JsonElement Decode(byte[] bytes) => DagCborJson.ToJsonElement(CBORObject.DecodeFromBytes(bytes));

    private sealed record ListedRecord(string Collection, string Rkey, string Cid,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Value);
    private sealed record ListedOperation(string Rev, string Collection, string Rkey,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Cid,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Prev,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Value);
    private sealed record RecordsPage(ListedRecord[] Records,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cursor);
    private sealed record OpsPage(ListedOperation[] Ops, ComAtproto.Space.DefsCommit Commit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cursor);
    private sealed record BlobsPage(IReadOnlyList<string> Cids,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cursor);
}
