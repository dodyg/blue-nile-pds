using System.Text.Json;
using System.Text.Json.Serialization;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Xrpc;
using Microsoft.AspNetCore.Mvc;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Endpoints.Xrpc.Org.Atgrp;

/// <summary>Joining and leaving the Atmosphere Groups hosted here (https://tangled.org/atmospheregroups.org/spec).</summary>
public static class GroupMembershipEndpoints
{
    public static RouteGroupBuilder MapGroupMembershipEndpoints(this RouteGroupBuilder group)
    {
        var personal = group.MapGroup("").WithMetadata(new RequestSizeLimitAttribute(64 * 1024)).RequireRateLimiting("repo-write");
        personal.MapPost("org.atgrp.requestJoin", RequestJoinAsync);
        personal.MapPost("org.atgrp.cancelJoinRequest", CancelJoinRequestAsync);
        personal.MapPost("org.atgrp.leaveGroup", LeaveGroupAsync);

        var managed = group.MapGroup("").WithMetadata(new AccessFullAttribute(true, true, true));
        managed.MapGet("org.atgrp.listJoinRequests", ListJoinRequestsAsync);
        managed.MapPost("org.atgrp.denyJoinRequest", DenyJoinRequestAsync).RequireRateLimiting("repo-write");
        return group;
    }

    private static Task<IResult> RequestJoinAsync(HttpContext context, GroupCaller caller, ActorRepositoryProvider actors, TimeProvider clock, CancellationToken ct) =>
        caller.HandleAsync(context, "org.atgrp.requestJoin", async member =>
        {
            var input = await ReadAsync<JoinInput>(context, ct);
            if (input.Message is not null && (input.Message.Length > 20000 || new System.Globalization.StringInfo(input.Message).LengthInTextElements > 2000))
                throw Error("InvalidRequest", "The message is too long.");

            await using var actor = actors.Open(await caller.FindGroupAsync(input.Group));
            var join = await actor.Spaces.JoinGroupAsync(member, input.Invite, input.Message, clock.GetUtcNow(), ct);
            if (join.Request is { } request)
                return Results.Json(new { status = "pending", request = View(request) }, Options);
            return Results.Json(new { status = "admitted", membership = new { uri = join.MembershipUri, cid = join.MembershipCid } });
        }, ct);

    private static Task<IResult> CancelJoinRequestAsync(HttpContext context, GroupCaller caller, ActorRepositoryProvider actors, CancellationToken ct) =>
        caller.HandleAsync(context, "org.atgrp.cancelJoinRequest", async member =>
        {
            var input = await ReadAsync<GroupInput>(context, ct);
            await using var actor = actors.Open(await caller.FindGroupAsync(input.Group));
            await actor.Spaces.RemoveJoinRequestAsync(member, ct);
            return Results.Ok();
        }, ct);

    private static Task<IResult> LeaveGroupAsync(HttpContext context, GroupCaller caller, ActorRepositoryProvider actors, OAuthStore sessions, CancellationToken ct) =>
        caller.HandleAsync(context, "org.atgrp.leaveGroup", async member =>
        {
            var input = await ReadAsync<GroupInput>(context, ct);
            await using var actor = actors.Open(await caller.FindGroupAsync(input.Group));
            await actor.Spaces.LeaveGroupAsync(member, ct);
            await sessions.EndMemberAsync(input.Group!, member, ct);
            return Results.Ok();
        }, ct);

    private static async Task<IResult> ListJoinRequestsAsync(HttpContext context, ActorRepositoryProvider actors, CancellationToken ct, string? cursor, int limit = 50)
    {
        if (limit is < 1 or > 100)
            throw Error("InvalidRequest", "Expected a limit from 1 through 100.");

        var auth = context.GetAuthOutput().AccessCredentials;
        await using var actor = actors.Open(auth.Did);
        await CheckMemberAsync(auth, actor, ct);
        var requests = await actor.Spaces.ListJoinRequestsAsync(cursor, limit, ct);
        string? next = null;
        if (requests.Count == limit)
            next = SpaceWriterRepository.JoinRequestCursor(requests[^1]);
        return Results.Json(new { cursor = next, requests = requests.Select(View) }, Options);
    }

    private static async Task<IResult> DenyJoinRequestAsync(DenyInput input, HttpContext context, ActorRepositoryProvider actors, CancellationToken ct)
    {
        if (input.Member is null || !IsDid(input.Member))
            throw Error("InvalidRequest", "Expected a member DID.");

        var auth = context.GetAuthOutput().AccessCredentials;
        await using var actor = actors.Open(auth.Did);
        await CheckMemberAsync(auth, actor, ct);
        await actor.Spaces.RemoveJoinRequestAsync(input.Member, ct);
        return Results.Ok();
    }

    /// <summary>A member the group has taken down does nothing for it.</summary>
    internal static async Task CheckMemberAsync(AuthVerifier.AccessCredentials auth, ActorRepository actor, CancellationToken ct)
    {
        if (auth.Member is { } member)
            await actor.Spaces.RequireGroupMemberAsync(member.Did, null, ct);
    }

    internal static async Task<T> ReadAsync<T>(HttpContext context, CancellationToken ct) where T : class
    {
        try
        {
            if (context.Request.HasJsonContentType() && await context.Request.ReadFromJsonAsync<T>(ct) is { } input)
                return input;
        }
        catch (JsonException)
        {
        }
        throw Error("InvalidRequest", "Expected a JSON body with the method's fields.");
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static object View(GroupJoinRequest request) => new { member = request.Did, request.CreatedAt, request.Message };

    private sealed record JoinInput([property: JsonRequired] string? Group, string? Invite, string? Message);
    private sealed record GroupInput([property: JsonRequired] string? Group);
    private sealed record DenyInput([property: JsonRequired] string? Member);
}

/// <summary>
/// Finds out who asks for something in their own name: the issuer of a service token, or someone with an account here whose app names this
/// host's group service. A call that names another host's service goes there.
/// </summary>
public sealed class GroupCaller(AuthVerifier verifier, SpaceFederationProof proof, AccountRepository accounts, ActorRepositoryProvider actors, ServiceConfig service)
{
    public async Task<IResult> HandleAsync(HttpContext context, string method, Func<string, Task<IResult>> handle, CancellationToken ct)
    {
        var target = context.Request.Headers["atproto-proxy"].ToString();
        if (target.Length == 0)
            return await handle(await proof.VerifyCallerAsync(context.Request.Headers.Authorization.ToString(), service.Did, method, ct));

        var auth = await verifier.AccessStandardAsync(context, true, true, true);
        if (target == service.Did + "#atgrp")
        {
            OAuthAccess.RequireRpc(auth.AccessCredentials, method, target);
            return await handle(auth.AccessCredentials.Did);
        }

        context.Items["AuthOutput"] = auth;
        return await AppViewProxyEndpoints.ForwardAsync(context);
    }

    public async Task<string> FindGroupAsync(string? group)
    {
        if (group is null || !IsDid(group))
            throw Error("InvalidRequest", "Expected a group DID.");
        if (await accounts.GetAccountAsync(group, new(true, true)) is not { SoftDeleted: false, SuspendedAt: null, DeactivatedAt: null } || !actors.Exists(group))
            throw Error("GroupNotFound", "The group is not hosted here.");
        return group;
    }
}
