using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Common;
using System.Text.Json;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Xrpc;
using PeterO.Cbor;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Space;

public static class SpaceMigrationEndpoints
{
    public static RouteGroupBuilder MapSpaceMigrationEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("com.atproto.space.exportSpaceMeta", ExportMetaAsync);
        var imports = group.MapGroup("").WithMetadata(new AccessFullAttribute())
            .RequireRateLimiting("repo-write");
        imports.MapPost("com.atproto.space.importSpaceMeta", ImportMetaAsync);
        imports.MapPost("com.atproto.space.importRepo", ImportRepoAsync);
        return group;
    }

    private static async Task ExportMetaAsync(string space, HttpContext context, AuthVerifier verifier,
        ActorRepositoryProvider actors, CancellationToken ct)
    {
        if (!SpaceReference.TryParse(space, out var reference))
            throw Error("InvalidRequest", "Expected a space reference.");

        var auth = await RecoveryAccountAsync(context, verifier);
        RequireOwner(auth, reference);
        if (auth.IsOAuth && !Grants(auth).Any(grant => grant.AllowsAction(auth.Did, reference, SpaceAction.ReadSelf)))
            throw Error("NotAuthorized", "The OAuth grant does not allow exporting the space.");

        await using var actor = actors.Open(auth.Did);
        var archive = await actor.SpaceAuthority.ExportMetaAsync(reference, ct);
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.ContentType = SpaceStar.MediaType;
        await archive.WriteAsync(context.Response.Body, ct);
    }

    private static async Task<IResult> ImportMetaAsync(HttpContext context, ServerEnvironment environment,
        ActorRepositoryProvider actors, AccountRepository accounts, CancellationToken ct)
    {
        var auth = await ImportAccountAsync(context, accounts);
        var reader = await OpenAsync(context, environment, "InvalidSpaceMeta", ct);
        SpaceMetaArchive archive;
        try
        {
            var reference = SpaceMetaArchive.ReadReference(reader.Metadata);
            RequireOwner(auth, reference);
            if (auth.IsOAuth)
            {
                var grants = Grants(auth);
                if (!grants.Any(grant => grant.AllowsManagement(auth.Did, reference, SpaceManagement.Create)) ||
                    !grants.Any(grant => grant.AllowsManagement(auth.Did, reference, SpaceManagement.Update)))
                    throw Error("NotAuthorized", "The OAuth grants must allow creating and updating the space.");
            }
            archive = await SpaceMetaArchive.ReadAsync(reader, reference, ct);
            SpaceAuthorityEndpoints.RequireSupported(archive.Policy, environment);
        }
        catch (Exception e) when (e is InvalidDataException or CBORException or DagCborEncodingException or JsonException || e is XRPCError { Error: "UnsupportedPolicy" or "InvalidRequest" })
        {
            throw Error("InvalidSpaceMeta", "The STAR space metadata is invalid.");
        }

        await using var actor = actors.Open(auth.Did);
        await actor.SpaceAuthority.ImportMetaAsync(archive, ct);
        return Results.Ok();
    }

    private static async Task<IResult> ImportRepoAsync(HttpContext context, ServerEnvironment environment,
        ActorRepositoryProvider actors, AccountRepository accounts, CancellationToken ct)
    {
        var auth = await ImportAccountAsync(context, accounts);
        var reader = await OpenAsync(context, environment, "InvalidRepoFile", ct);
        SpaceReference reference;
        SpaceRepoArchive archive;
        try
        {
            var commit = SpaceRepoStar.ReadCommit(reader.Metadata);
            if (commit.Repo.Value != auth.Did)
                throw Error("RepoMismatch", "The archive repo does not match the authenticated account.");
            if (!SpaceReference.TryParse(commit.Space, out var space))
                throw new InvalidDataException("Invalid repo reference.");
            reference = space;
            if (auth.IsOAuth)
            {
                var grants = Grants(auth);
                if (!grants.Any(grant => grant.AllowsAction(auth.Did, reference, SpaceAction.Read)) ||
                    !new[] { SpaceAction.Create, SpaceAction.Update, SpaceAction.Delete }.All(action =>
                        grants.Any(grant => grant.AllowsAction(auth.Did, reference, action, "*"))))
                    throw Error("NotAuthorized", "The OAuth grants must allow whole-space read and writes to every collection.");
            }
            archive = await SpaceRepoArchive.ReadAsync(reader, commit, ct);
        }
        catch (Exception e) when (e is InvalidDataException or CBORException or DagCborEncodingException or JsonException)
        {
            throw Error("InvalidRepoFile", "The STAR repo did not pass verification.");
        }

        await using var actor = actors.Open(auth.Did);
        if (reference.Authority == auth.Did)
            await actor.SpaceAuthority.ImportRepoAsync(reference, archive, ct);
        else
            await actor.Spaces.ImportRepoAsync(reference, archive, ct);
        return Results.Ok();
    }

    private static async Task<AuthVerifier.AccessCredentials> ImportAccountAsync(HttpContext context, AccountRepository accounts)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var account = await accounts.GetAccountAsync(auth.Did, new(true, true));
        if (account is null || account.SoftDeleted || account.SuspendedAt is not null)
            throw new XRPCError(ResponseType.Forbidden, "Forbidden", "The destination account is unavailable.");
        return auth;
    }

    internal static async Task<AuthVerifier.AccessCredentials> RecoveryAccountAsync(HttpContext context, AuthVerifier verifier)
    {
        var auth = await verifier.ValidateAccessTokenAsync(context,
            [AuthVerifier.ScopeMap[AuthVerifier.AuthScope.Access], AuthVerifier.ScopeMap[AuthVerifier.AuthScope.Takendown]]);
        return auth.AccessCredentials;
    }

    private static SpacePermission[] Grants(AuthVerifier.AccessCredentials auth) =>
        auth.SpaceGrants.Select(SpacePermission.Parse).OfType<SpacePermission>().ToArray();

    private static void RequireOwner(AuthVerifier.AccessCredentials auth, SpaceReference reference)
    {
        if (auth.Did != reference.Authority)
            throw Error("NotAuthorized", "The authenticated account must be the space authority.");
    }

    private static async Task<SpaceStar.Reader> OpenAsync(HttpContext context, ServerEnvironment environment,
        string error, CancellationToken ct)
    {
        if (!environment.PDS_ACCEPTING_REPO_IMPORTS || !environment.PDS_ACCEPTING_SPACE_IMPORTS)
            throw Error("InvalidRequest", "This service is not accepting Spaces imports.");
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) ||
            !string.Equals(type.MediaType, SpaceStar.MediaType, StringComparison.OrdinalIgnoreCase))
            throw new XRPCError(ResponseType.UnsupportedMediaType, "UnsupportedMediaType", "Expected a STAR archive.");

        var max = environment.PDS_MAX_REPO_IMPORT_SIZE;
        if (context.Request.ContentLength > max)
            throw new XRPCError(ResponseType.PayloadTooLarge, "PayloadTooLarge", "The STAR archive exceeds the import size limit.");
        var bodyLimit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false })
            bodyLimit.MaxRequestBodySize = max;

        try
        {
            return await SpaceStar.OpenAsync(context.Request.Body, max, ct);
        }
        catch (InvalidDataException)
        {
            throw Error(error, "The STAR header is invalid.");
        }
    }
}
