using System.Text.Json;
using System.Text.Json.Serialization;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Repo;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Repo;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Xrpc;
using Microsoft.AspNetCore.Mvc;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Space;

public static class SpaceWriterEndpoints
{
    private const string Apply = "com.atproto.space.applyWrites";

    public static RouteGroupBuilder MapSpaceWriterEndpoints(this RouteGroupBuilder group)
    {
        var writes = group.MapGroup("").WithMetadata(new AccessFullAttribute(true, true, true))
            .WithMetadata(new RequestSizeLimitAttribute(1_000_000)).RequireRateLimiting("repo-write");
        writes.MapPost("com.atproto.space.createRecord", CreateAsync);
        writes.MapPost("com.atproto.space.putRecord", PutAsync);
        writes.MapPost("com.atproto.space.deleteRecord", DeleteAsync);
        writes.MapPost(Apply, ApplyAsync);
        writes.MapPost("com.atproto.space.clearRecords", ClearAsync);
        return group;
    }

    private static Task<IResult> CreateAsync(RecordInput input, HttpContext context, ActorRepositoryProvider actors,
        ILexiconDocumentResolver lexicons, ServerEnvironment environment, CancellationToken ct) =>
        WriteRecordAsync(input, SpaceWriteAction.Create, context, actors, lexicons, environment, ct);

    private static Task<IResult> PutAsync(RecordInput input, HttpContext context, ActorRepositoryProvider actors,
        ILexiconDocumentResolver lexicons, ServerEnvironment environment, CancellationToken ct) =>
        WriteRecordAsync(input, SpaceWriteAction.Put, context, actors, lexicons, environment, ct);

    private static async Task<IResult> WriteRecordAsync(RecordInput input, SpaceWriteAction action, HttpContext context,
        ActorRepositoryProvider actors, ILexiconDocumentResolver lexicons, ServerEnvironment environment, CancellationToken ct)
    {
        var (auth, space) = Target(context, input.Space, input.Repo);
        var uri = ParseRecord(space, auth.Did, input.Collection, input.Rkey, action);
        var result = ValidateRecord(uri, input.Record, input.Validate, environment);
        var authorize = await AuthorizerAsync(auth, space, lexicons, ct);
        await using var actor = actors.Open(auth.Did);
        await actor.Spaces.ApplyUserWritesAsync(space, [new(uri, action, input.Record)], true, authorize, ct, auth.Member?.Did, StillOpen(context, auth.Did));
        return Results.Json(result, SpaceWireJson.Options);
    }

    private static async Task<IResult> DeleteAsync(DeleteInput input, HttpContext context, ActorRepositoryProvider actors, OAuthStore sessions,
        ILexiconDocumentResolver lexicons, CancellationToken ct)
    {
        var (auth, space) = Target(context, input.Space, input.Repo);
        var uri = ParseRecord(space, auth.Did, input.Collection, input.Rkey, SpaceWriteAction.Delete);
        var authorize = await AuthorizerAsync(auth, space, lexicons, ct);
        await using var actor = actors.Open(auth.Did);
        await actor.Spaces.ApplyUserWritesAsync(space, [new(uri, SpaceWriteAction.Delete)], true, authorize, ct, auth.Member?.Did, StillOpen(context, auth.Did));
        await EndSessionsAsync(sessions, actor.Spaces, space, [new(uri, SpaceWriteAction.Delete)], ct);
        return Results.Json(new { });
    }

    private static async Task<IResult> ApplyAsync(ApplyInput input, HttpContext context, ActorRepositoryProvider actors, OAuthStore sessions,
        ILexiconDocumentResolver lexicons, ServerEnvironment environment, CancellationToken ct)
    {
        var (auth, space) = Target(context, input.Space, input.Repo);
        if (input.Writes is null || input.Writes.Length > 200)
            throw Error("InvalidRequest", "Expected up to 200 writes.");

        var writes = new List<SpaceWrite>(input.Writes.Length);
        var results = new List<object>(input.Writes.Length);
        foreach (var operation in input.Writes)
        {
            var action = operation?.Type switch
            {
                Apply + "#create" => SpaceWriteAction.Create,
                Apply + "#update" => SpaceWriteAction.Update,
                Apply + "#delete" => SpaceWriteAction.Delete,
                _ => throw Error("InvalidRequest", "Unsupported space write action.")
            };
            var uri = ParseRecord(space, auth.Did, operation!.Collection, operation.Rkey, action);
            writes.Add(new(uri, action, operation.Value));
            if (action == SpaceWriteAction.Delete)
            {
                results.Add(new Dictionary<string, object> { ["$type"] = Apply + "#deleteResult" });
                continue;
            }
            var record = ValidateRecord(uri, operation.Value, input.Validate, environment);
            results.Add(new Dictionary<string, object>
            {
                ["$type"] = Apply + (action == SpaceWriteAction.Create ? "#createResult" : "#updateResult"),
                ["uri"] = record.Uri,
                ["cid"] = record.Cid,
                ["validationStatus"] = record.ValidationStatus
            });
        }

        if (writes.Count != 0)
        {
            var authorize = await AuthorizerAsync(auth, space, lexicons, ct);
            await using var actor = actors.Open(auth.Did);
            await actor.Spaces.ApplyUserWritesAsync(space, writes, true, authorize, ct, auth.Member?.Did, StillOpen(context, auth.Did));
            await EndSessionsAsync(sessions, actor.Spaces, space, writes, ct);
        }
        return Results.Json(new { results }, SpaceWireJson.Options);
    }

    private static async Task<IResult> ClearAsync(ClearInput input, HttpContext context, ActorRepositoryProvider actors,
        ILexiconDocumentResolver lexicons, CancellationToken ct)
    {
        var (auth, space) = Target(context, input.Space, input.Repo);
        var authorize = await CollectionAuthorizerAsync(auth, space, lexicons, ct);
        await using var actor = actors.Open(auth.Did);
        await actor.Spaces.ClearRecordsAsync(space, collection => authorize(SpaceAction.Delete, collection), ct, StillOpen(context, auth.Did));
        return Results.Json(new { });
    }

    private static Func<Task> StillOpen(HttpContext context, string did) => () => context.RequestServices.GetRequiredService<AuthVerifier>().CheckAccountAsync(did);

    // Without a membership they are refused anyway. This keeps them from working again if the person comes back.
    private static async Task EndSessionsAsync(OAuthStore sessions, SpaceWriterRepository repo, SpaceReference space, IReadOnlyList<SpaceWrite> writes, CancellationToken ct)
    {
        if (space.SpaceType != GroupRecords.MembersSpace)
            return;
        foreach (var write in writes.Where(write => write.Action == SpaceWriteAction.Delete && write.Uri.Collection == GroupRecords.Membership))
        {
            if (await repo.IsGroupMemberAsync(write.Uri.Key, ct))
                continue;
            foreach (var member in GroupRecords.MemberDids(write.Uri.Key))
                await sessions.EndMemberAsync(space.Authority, member, ct);
        }
    }

    private static (AuthVerifier.AccessCredentials Auth, SpaceReference Space) Target(HttpContext context, string? space, string? repo)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        if (auth.Did != repo)
            throw new XRPCError(ResponseType.Forbidden, "Forbidden", "The repo must match the authenticated account.");
        return (auth, SpaceReference.TryParse(space, out var reference) ? reference :
            throw Error("InvalidRequest", "Expected a space reference."));
    }

    private static SpaceRecordUri ParseRecord(SpaceReference space, string did, string? collection, string? key, SpaceWriteAction action)
    {
        if (key is null && action == SpaceWriteAction.Create)
            key = TID.NextStr();
        if (!SpaceRecordUri.TryParse($"{space}/{did}/{collection}/{key}", out var uri))
            throw Error("InvalidRequest", "Expected a valid collection and record key.");

        SpaceWriterRepository.AssertUserCollection(uri.Collection);
        return uri;
    }

    private static RecordResult ValidateRecord(SpaceRecordUri uri, JsonElement value, bool? validate, ServerEnvironment environment)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw Error("InvalidRequest", "Expected a record object.");

        var tolerance = TimeSpan.FromMilliseconds(environment.PDS_RECORD_CREATED_AT_FUTURE_TOLERANCE_MS);
        var prepared = Prepare.PrepareCreate(uri.Author, uri.Collection, uri.Key, null, value, validate, tolerance);
        if (validate == true && prepared.ValidationStatus == ValidationStatus.Unknown)
            throw Error("InvalidRequest", "The server has no validator for the record's Lexicon.");
        return new(uri.ToString(), prepared.Cid.ToString(), prepared.ValidationStatus == ValidationStatus.Valid ? "valid" : "unknown");
    }

    private static async Task<Action<SpaceWrite>> AuthorizerAsync(AuthVerifier.AccessCredentials auth, SpaceReference space,
        ILexiconDocumentResolver lexicons, CancellationToken ct)
    {
        var authorize = await CollectionAuthorizerAsync(auth, space, lexicons, ct);
        return write => authorize(write.Action switch
        {
            SpaceWriteAction.Create => SpaceAction.Create,
            SpaceWriteAction.Update => SpaceAction.Update,
            SpaceWriteAction.Delete => SpaceAction.Delete,
            _ => throw new InvalidOperationException("Expected a resolved space write action.")
        }, write.Uri.Collection);
    }

    private static async Task<Action<SpaceAction, string>> CollectionAuthorizerAsync(AuthVerifier.AccessCredentials auth,
        SpaceReference space, ILexiconDocumentResolver lexicons, CancellationToken ct)
    {
        if (!auth.IsOAuth)
            return static (_, _) => { };

        var grants = auth.SpaceGrants.Select(SpacePermission.Parse).OfType<SpacePermission>().ToArray();
        SpaceTypeDeclaration? declaration = null;
        if (grants.Any(grant => grant.UsesDeclaredCollections(auth.Did, space)))
        {
            try
            {
                declaration = SpaceTypeDeclaration.Read(space.SpaceType, await lexicons.ResolveAsync(space.SpaceType, ct));
            }
            catch (Exception e) when (SpaceAuthorizationService.IsResolutionFailure(e, ct) || e is DnsClient.DnsResponseException)
            {
                // Explicit collection grants can still authorize the operation.
            }
        }

        return (action, collection) =>
        {
            if (!grants.Any(grant => grant.AllowsAction(auth.Did, space, action, collection, declaration)))
                throw Error("NotAuthorized", "The OAuth grant does not allow this collection operation.");
        };
    }

    private sealed record RecordInput([property: JsonRequired] string? Space, [property: JsonRequired] string? Repo,
        [property: JsonRequired] string? Collection, string? Rkey, [property: JsonRequired] JsonElement Record, bool? Validate);
    private sealed record DeleteInput([property: JsonRequired] string? Space, [property: JsonRequired] string? Repo,
        [property: JsonRequired] string? Collection, [property: JsonRequired] string? Rkey);
    private sealed record ClearInput([property: JsonRequired] string? Space, [property: JsonRequired] string? Repo);
    private sealed record ApplyInput([property: JsonRequired] string? Space, [property: JsonRequired] string? Repo,
        [property: JsonRequired] WriteInput?[]? Writes, bool? Validate);
    private sealed record WriteInput([property: JsonPropertyName("$type"), JsonRequired] string? Type,
        [property: JsonRequired] string? Collection, string? Rkey, JsonElement Value);
    private sealed record RecordResult(string Uri, string Cid, string ValidationStatus);
}
