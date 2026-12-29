using System.Text.Json;
using System.Text.Json.Serialization;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Space;

public static class SpaceAuthorityEndpoints
{
    public static RouteGroupBuilder MapSpaceAuthorityEndpoints(this RouteGroupBuilder group)
    {
        var account = group.MapGroup("").WithMetadata(new AccessFullAttribute(true, true, true));
        account.MapPost("com.atproto.space.createSpace", CreateAsync).RequireRateLimiting("repo-write");
        account.MapGet("com.atproto.space.getSpace", GetAsync);
        account.MapPost("com.atproto.space.updateSpace", UpdateAsync).RequireRateLimiting("repo-write");
        account.MapPost("com.atproto.space.deleteSpace", DeleteAsync).RequireRateLimiting("repo-write");
        group.MapGet("com.atproto.space.listSpaces", ListSpacesAsync);
        account.MapPost("com.atproto.space.removeWriter", RemoveWriterAsync).RequireRateLimiting("repo-write");
        account.MapGet("com.atproto.space.getDelegationToken", GetDelegation).RequireRateLimiting("auth-sensitive");
        account.MapGet("com.atproto.memberspace.listMembers", ListMembersAsync);
        account.MapPost("com.atproto.memberspace.putMembers", PutMembersAsync).RequireRateLimiting("repo-write");
        account.MapPost("com.atproto.memberspace.removeMembers", RemoveMembersAsync).RequireRateLimiting("repo-write");
        group.MapPost("com.atproto.space.authorizeSpaceSync", AuthorizeSyncAsync).RequireRateLimiting("auth-sensitive");
        return group;
    }

    private static async Task<IResult> CreateAsync(SpaceWireJson.CreateSpace input, HttpContext context,
        ActorRepositoryProvider actors, ServerEnvironment environment, CancellationToken ct)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var space = Parse($"at:space/{auth.Did}/{input.SpaceType}/{input.Skey ?? TID.NextStr()}");
        RequireManagement(auth, space, SpaceManagement.Create);
        var policy = ParsePolicy(input.Policy, environment);
        await using var actor = actors.Open(auth.Did);
        await actor.SpaceAuthority.CreateAsync(space, policy, ct, auth.Member?.Did);
        return Results.Json(new { space = space.ToString() });
    }

    private static async Task<IResult> GetAsync(string space, HttpContext context, ActorRepositoryProvider actors,
        CancellationToken ct)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var reference = Parse(space);
        RequireOwner(auth, reference);
        RequireAction(auth, reference, SpaceAction.ReadSelf);
        await using var actor = actors.Open(auth.Did);
        var state = await actor.SpaceAuthority.GetAsync(reference, null, ct);
        return Results.Json(new SpaceWireJson.SpacePolicy(space, state.Policy.Value), SpaceWireJson.Options);
    }

    private static async Task<IResult> UpdateAsync(SpaceWireJson.SpacePolicy input, HttpContext context,
        ActorRepositoryProvider actors, ServerEnvironment environment, CancellationToken ct)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var space = Parse(input.Space);
        RequireManagement(auth, space, SpaceManagement.Update);
        var policy = ParsePolicy(input.Policy, environment);
        await using var actor = actors.Open(auth.Did);
        await actor.SpaceAuthority.UpdateAsync(space, policy, ct, auth.Member?.Did);
        return Results.Ok();
    }

    private static async Task<IResult> DeleteAsync(SpaceInput input, HttpContext context, ActorRepositoryProvider actors,
        CancellationToken ct)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var space = Parse(input.Space);
        RequireManagement(auth, space, SpaceManagement.Delete);
        await using var actor = actors.Open(auth.Did);
        await actor.SpaceAuthority.DeleteAsync(space, ct, auth.Member?.Did);
        return Results.Ok();
    }

    private static async Task<IResult> RemoveWriterAsync(WriterInput input, HttpContext context,
        ActorRepositoryProvider actors, CancellationToken ct)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var space = Parse(input.Space);
        RequireManagement(auth, space, SpaceManagement.Update);
        if (input.Repo is null || !IsDid(input.Repo))
            throw Error("InvalidRequest", "Expected a writer DID.");

        await using var actor = actors.Open(auth.Did);
        await actor.SpaceAuthority.RemoveWriterAsync(space, input.Repo, ct, auth.Member?.Did);
        return Results.Ok();
    }

    private static async Task<IResult> ListSpacesAsync(HttpContext context, ActorRepositoryProvider actors, AuthVerifier verifier,
        CancellationToken ct, string? spaceDid, string? spaceType, string? cursor, int limit = 50)
    {
        ValidateLimit(limit, 100);
        if (spaceDid is not null && !IsDid(spaceDid) ||
            spaceType is not null && !SpaceReference.IsNsid(spaceType))
            throw Error("InvalidRequest", "Invalid space listing filter.");
        if (cursor is not null && !SpaceReference.TryParse(cursor, out _))
            throw Error("InvalidCursor", "Invalid space cursor.");

        var auth = await SpaceMigrationEndpoints.RecoveryAccountAsync(context, verifier);
        if (auth.IsOAuth && !auth.SpaceGrants.Any(scope => SpacePermission.Parse(scope)?.AllowsListing(auth.Did, spaceDid, spaceType, auth.Member is not null) == true))
            throw Error("NotAuthorized", "The OAuth grant does not allow the requested listing filters.");

        await using var actor = actors.Open(auth.Did);
        var spaces = await actor.SpaceAuthority.ListSpacesAsync(spaceDid, spaceType, cursor, limit, ct);
        var next = spaces.Count == limit ? spaces[^1].Space : null;
        if (auth.Member is { } member)
        {
            // The cursor names a space, so it may only be one that they can see.
            var grants = auth.SpaceGrants.Select(SpacePermission.Parse).OfType<SpacePermission>().ToArray();
            var visible = new List<SpaceListing>();
            while (true)
            {
                visible.AddRange(spaces.Where(item => SpaceReference.TryParse(item.Space, out var space) && member.MayReadOwn(space) &&
                    grants.Any(grant => grant.AllowsAction(auth.Did, space, SpaceAction.ReadSelf))));
                if (visible.Count >= limit || next is null)
                    break;
                spaces = await actor.SpaceAuthority.ListSpacesAsync(spaceDid, spaceType, next, limit, ct);
                next = spaces.Count == limit ? spaces[^1].Space : null;
            }

            spaces = visible.Take(limit).ToList();
            next = visible.Count >= limit ? spaces[^1].Space : null;
        }
        return Results.Json(new SpacesOutput(spaces, next), SpaceWireJson.Options);
    }

    private static async Task<IResult> ListMembersAsync(string space, HttpContext context, ActorRepositoryProvider actors,
        CancellationToken ct, string? cursor, int limit = 100)
    {
        ValidateLimit(limit, 1000);
        if (cursor is not null && !IsDid(cursor))
            throw Error("InvalidCursor", "Invalid membership cursor.");

        var auth = context.GetAuthOutput().AccessCredentials;
        var reference = Parse(space);
        RequireOwner(auth, reference);
        RequireAction(auth, reference, SpaceAction.ReadSelf);
        await using var actor = actors.Open(auth.Did);
        var members = await actor.SpaceAuthority.ListMembersAsync(reference, cursor, limit, ct);
        return Results.Json(new MembersOutput(members.Select(member => new MemberInput(member.Did, member.Read, member.Write)).ToArray(),
            members.Count == 0 ? null : members[^1].Did), SpaceWireJson.Options);
    }

    private static async Task<IResult> PutMembersAsync(PutMembersInput input, HttpContext context,
        ActorRepositoryProvider actors, CancellationToken ct)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var space = Parse(input.Space);
        RequireManagement(auth, space, SpaceManagement.Update);
        if (input.Members is null || input.Members.Length > 100 ||
            input.Members.Any(member => member?.Did is null || !IsDid(member.Did)))
            throw Error("InvalidRequest", "Expected up to 100 valid members.");

        await using var actor = actors.Open(auth.Did);
        await actor.SpaceAuthority.UpdateMembersAsync(space,
            input.Members.Select(member => new SpaceMemberChange(member!.Did!, member.Read, member.Write)).ToArray(), ct, auth.Member?.Did);
        return Results.Ok();
    }

    private static async Task<IResult> RemoveMembersAsync(RemoveMembersInput input, HttpContext context,
        ActorRepositoryProvider actors, CancellationToken ct)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var space = Parse(input.Space);
        RequireManagement(auth, space, SpaceManagement.Update);
        if (input.Dids is null || input.Dids.Length > 100 || input.Dids.Any(did => did is null || !IsDid(did)))
            throw Error("InvalidRequest", "Expected up to 100 valid member DIDs.");

        await using var actor = actors.Open(auth.Did);
        await actor.SpaceAuthority.UpdateMembersAsync(space,
            input.Dids.Select(did => new SpaceMemberChange(did!, null, null)).ToArray(), ct, auth.Member?.Did);
        return Results.Ok();
    }

    private static IResult GetDelegation(string space, HttpContext context, SpaceAuthorizationService authorization)
    {
        var auth = context.GetAuthOutput().AccessCredentials;
        var reference = Parse(space);
        RequireAction(auth, reference, SpaceAction.Read);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { token = authorization.IssueDelegation(reference, auth.Did) });
    }

    private static async Task<IResult> AuthorizeSyncAsync(AuthorizeInput input, HttpContext context,
        SpaceAuthorizationService authorization, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (input.Notify is { } notify && (!SpaceFederationTransport.IsEndpoint(notify.Endpoint) || notify.Token is not { Length: > 0 and <= 512 }))
            throw Error("InvalidRequest", "Expected a public HTTPS callback endpoint and registration token.");
        return Results.Json(await authorization.AuthorizeSyncAsync(Parse(input.Space), input.CredentialKey, input.DelegationToken,
            input.ClientAttestation, input.Notify, ct), SpaceWireJson.Options);
    }

    private static AuthorityPolicy ParsePolicy(JsonElement value, ServerEnvironment environment)
    {
        var policy = AuthorityPolicy.Parse(value);
        RequireSupported(policy, environment);
        return policy;
    }

    internal static void RequireSupported(AuthorityPolicy policy, ServerEnvironment environment)
    {
        if (policy.Type == Group && !environment.PDS_GROUPS_ENABLED)
            throw Error("UnsupportedPolicy", "This server does not host groups.");
    }

    private static SpaceReference Parse(string? space) => SpaceReference.TryParse(space, out var reference)
        ? reference : throw Error("InvalidRequest", "Expected a space reference.");

    private static void ValidateLimit(int limit, int max)
    {
        if (limit < 1 || limit > max)
            throw Error("InvalidRequest", $"Expected a limit from 1 through {max}.");
    }

    private static void RequireOwner(AuthVerifier.AccessCredentials auth, SpaceReference space)
    {
        if (auth.Did != space.Authority)
            throw Error("NotAuthorized", "The account is not the authority of this space.");
    }

    private static void RequireAction(AuthVerifier.AccessCredentials auth, SpaceReference space, SpaceAction action)
    {
        if (auth.IsOAuth && !auth.SpaceGrants.Any(scope => SpacePermission.Parse(scope)?.AllowsAction(auth.Did, space, action) == true))
            throw Error("NotAuthorized", "The OAuth grant does not allow this space operation.");
        if (auth.Member?.MayRead(space) == false)
            throw GroupMember.Refuse("Forbidden", "Your roles don't let you read this space.");
    }

    private static void RequireManagement(AuthVerifier.AccessCredentials auth, SpaceReference space, SpaceManagement operation)
    {
        RequireOwner(auth, space);
        if (auth.IsOAuth && !auth.SpaceGrants.Any(scope => SpacePermission.Parse(scope)?.AllowsManagement(auth.Did, space, operation) == true))
            throw Error("NotAuthorized", "The OAuth grant does not allow this space operation.");
    }

    private sealed record SpaceInput([property: JsonRequired] string? Space);
    private sealed record WriterInput([property: JsonRequired] string? Space, [property: JsonRequired] string? Repo);

    private sealed record MemberInput([property: JsonRequired] string? Did,
        [property: JsonRequired] bool Read, [property: JsonRequired] bool Write);

    private sealed record PutMembersInput([property: JsonRequired] string? Space,
        [property: JsonRequired] MemberInput?[]? Members);
    private sealed record RemoveMembersInput([property: JsonRequired] string? Space,
        [property: JsonRequired] string?[]? Dids);

    private sealed record AuthorizeInput([property: JsonRequired] string? Space,
        [property: JsonRequired] string? CredentialKey, string? DelegationToken, string? ClientAttestation, SpaceNotifyTarget? Notify);

    private sealed record MembersOutput(MemberInput[] Members,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cursor);
    private sealed record SpacesOutput(IReadOnlyList<SpaceListing> Spaces,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cursor);
}
