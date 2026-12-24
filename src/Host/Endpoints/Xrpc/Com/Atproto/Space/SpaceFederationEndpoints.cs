using System.Text.Json;
using System.Text.Json.Serialization;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Services;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Xrpc;
using Microsoft.AspNetCore.Mvc;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Space;

public static class SpaceFederationEndpoints
{
    public static RouteGroupBuilder MapSpaceFederationEndpoints(this RouteGroupBuilder group)
    {
        var notices = group.MapGroup("").WithMetadata(new RequestSizeLimitAttribute(128 * 1024))
            .RequireRateLimiting("repo-write");
        notices.MapPost(SpaceFederationService.NotifyRepo, NotifyRepoAsync);
        notices.MapPost(SpaceFederationService.NotifyRevoked, NotifyRevokedAsync);
        group.MapGet("com.atproto.space.listWriters", ListWritersAsync);
        return group;
    }

    private static async Task<IResult> NotifyRepoAsync(RepoUpdate input, HttpContext context, SpaceFederationProof proof,
        SpaceFederationService federation, CancellationToken ct)
    {
        var reference = Parse(input.Space);
        if (input.Repo is null || input.RepoRev is null)
            throw Error("InvalidRequest", "Expected a repo DID and revision.");

        var audience = await proof.VerifyAsync(context.Request.Headers.Authorization.ToString(),
            input.Repo, SpaceFederationService.NotifyRepo, ct);
        if (audience != reference.Authority && audience != reference.Authority + "#atproto_pds")
            throw new XRPCError(ResponseType.Forbidden, "Forbidden", "The service audience must match the space authority.");

        await federation.AdmitAsync(reference, input.Repo, input.RepoRev, SpaceWireJson.ReadBytes(input.Data), ct);
        return Results.Ok();
    }

    private static async Task<IResult> NotifyRevokedAsync(Revocation input, HttpContext context, SpaceFederationProof proof,
        SpaceFederationService federation, CancellationToken ct)
    {
        var reference = Parse(input.Space);
        if (input.Credentials is not { Length: >= 1 and <= 100 } ids ||
            ids.Any(id => id is not { Length: > 0 and <= SpaceCredentialVerifier.MaxTokenIdLength }))
            throw Error("InvalidRequest", "Expected 1 to 100 valid credential IDs.");

        var audience = await proof.VerifyAsync(context.Request.Headers.Authorization.ToString(),
            reference.Authority, SpaceFederationService.NotifyRevoked, ct);
        await federation.RevokeAsync(reference, audience, ids, ct);
        return Results.Ok();
    }

    private static async Task<IResult> ListWritersAsync(string space, HttpContext context, SpaceSyncAccess sync,
        CancellationToken ct, string? cursor, int limit = 100)
    {
        var reference = Parse(space);
        if (limit is < 1 or > 1000)
            throw Error("InvalidRequest", "Expected a limit from 1 through 1000.");
        if (cursor is not null && !SpaceFederationService.IsRevision(cursor))
            throw Error("InvalidCursor", "Expected a space revision cursor.");
        if (!context.Request.Headers.Authorization.ToString().StartsWith("Atproto-Space-Credential ", StringComparison.OrdinalIgnoreCase))
            throw new XRPCError(new AuthRequiredErrorDetail("A space credential is required."));

        try
        {
            var read = await sync.OpenAsync(context, reference, reference.Authority, ct);
            await using var actor = read.Actor;
            var writers = await actor.SpaceAuthority.ListWritersAsync(reference, cursor, limit, ct);
            var output = new WriterPage(writers.Select(writer => SpaceUpdate.ForWriter(writer)).ToArray(), writers.LastOrDefault()?.SpaceRev);
            return Results.Json(output, SpaceWireJson.Options);
        }
        catch (XRPCError e) when (e.Error == "RepoNotFound")
        {
            throw Error("SpaceNotFound", "The space was not found.");
        }
    }

    private static SpaceReference Parse(string? space) => SpaceReference.TryParse(space, out var reference)
        ? reference : throw Error("InvalidRequest", "Expected a space reference.");

    private sealed record RepoUpdate([property: JsonRequired] string? Space, [property: JsonRequired] string? Repo,
        [property: JsonRequired] string? RepoRev, [property: JsonRequired] JsonElement Data);
    private sealed record Revocation([property: JsonRequired] string? Space, [property: JsonRequired] string[]? Credentials);
    private sealed record WriterPage(Dictionary<string, object>[] Repos,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cursor);
}
