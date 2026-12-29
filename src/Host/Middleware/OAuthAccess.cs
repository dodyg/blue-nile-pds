using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Xrpc;
using static BlueNilePds.Host.Middleware.AuthVerifier;

namespace BlueNilePds.Host.Middleware;

/// <summary>
/// Decides which methods an OAuth session may call. Every OAuth token passes <see cref="Check"/>, and a method that isn't listed there is refused.
/// Methods whose permission depends on the request's body or its destination are let through here and call Require themselves.
/// </summary>
public static class OAuthAccess
{
    private static readonly string[] Forwarded = ["app.bsky.", "chat.bsky.", "com.atproto.moderation.", "tools.ozone.", "org.atgrp."];

    public static void Check(HttpContext context, AccessCredentials auth)
    {
        // Routing ignores letter case and a slash at the end, so the name comes from the route that was matched and not from the address.
        var path = context.Request.Path.Value ?? "";
        if (context.GetEndpoint() is RouteEndpoint { RoutePattern: { Parameters.Count: 0, RawText: { } route } })
            path = "/" + route.TrimStart('/');
        if (!path.StartsWith("/xrpc/", StringComparison.Ordinal))
            throw Missing("this address");

        var services = context.RequestServices;
        var host = services.GetRequiredService<ServiceConfig>().Did;
        var method = path[6..];
        if (auth.Member is not null && method is "com.atproto.space.clearRecords" or "com.atproto.space.exportSpaceMeta" or "com.atproto.space.importSpaceMeta" or
            "com.atproto.space.importRepo")
            throw Beyond("move or clear its spaces");
        switch (method)
        {
            // The space methods check the session's space permissions, which name the space.
            case "com.atproto.space.createSpace" or "com.atproto.space.getSpace" or "com.atproto.space.updateSpace" or "com.atproto.space.deleteSpace" or
                "com.atproto.space.listSpaces" or "com.atproto.space.removeWriter" or "com.atproto.space.getDelegationToken" or
                "com.atproto.memberspace.listMembers" or "com.atproto.memberspace.putMembers" or "com.atproto.memberspace.removeMembers" or
                "com.atproto.space.createRecord" or "com.atproto.space.putRecord" or "com.atproto.space.deleteRecord" or "com.atproto.space.applyWrites" or
                "com.atproto.space.clearRecords" or "com.atproto.space.getRecord" or "com.atproto.space.listRecords" or "com.atproto.space.getLatestCommit" or
                "com.atproto.space.listRepoOps" or "com.atproto.space.getBlob" or "com.atproto.space.listBlobs" or "com.atproto.space.getRepo" or
                "com.atproto.space.exportSpaceMeta" or "com.atproto.space.importSpaceMeta" or "com.atproto.space.importRepo":
            // These know the collection and the action once they have read the body.
            case "com.atproto.repo.createRecord" or "com.atproto.repo.putRecord" or "com.atproto.repo.deleteRecord" or "com.atproto.repo.applyWrites":
            // Shows the email only with the permission for it.
            case "com.atproto.server.getSession":
                return;

            case "com.atproto.repo.uploadBlob":
                RequireBlob(auth, context.Request.ContentType ?? "");
                return;
            case "com.atproto.repo.importRepo":
                RequireAccount(auth, "repo", true);
                return;
            case "com.atproto.server.checkAccountStatus":
                RequireAccount(auth, "repo", false);
                return;
            case "com.atproto.server.requestEmailUpdate" or "com.atproto.server.updateEmail" or "com.atproto.server.requestEmailConfirmation" or
                "com.atproto.server.confirmEmail":
                RequireAccount(auth, "email", true);
                return;
            case "com.atproto.identity.updateHandle":
                RequireIdentity(auth, "handle");
                return;
            case "com.atproto.identity.getRecommendedDidCredentials" or "com.atproto.identity.requestPlcOperationSignature" or
                "com.atproto.identity.signPlcOperation" or "com.atproto.identity.submitPlcOperation":
                RequireIdentity(auth, "*");
                return;
            case "com.atproto.server.getServiceAuth":
                var wanted = context.Request.Query["lxm"].ToString();
                if (wanted.Length == 0)
                    wanted = "*";
                RequireRpc(auth, wanted, context.Request.Query["aud"].ToString());
                return;
            case "com.atproto.moderation.createReport":
                RequireRpc(auth, method, services.GetRequiredService<ServerEnvironment>().PDS_REPORT_SERVICE_DID + "#atproto_labeler");
                return;
            case "app.bsky.actor.getPreferences" or "app.bsky.actor.putPreferences":
                RequireRpc(auth, method, (services.GetRequiredService<IBskyAppViewConfig>() as BskyAppViewConfig)?.Did + "#bsky_appview");
                return;
            case "org.atgrp.listJoinRequests" or "org.atgrp.denyJoinRequest" or "org.atgrp.mod.querySubjects" or "org.atgrp.mod.querySubjectHistory" or
                "org.atgrp.mod.updateSubject":
                RequireRpc(auth, method, host + "#atgrp");
                return;
            case "africa.bsky.setAccountProfile":
                RequireRepo(auth, "africa.bsky.account", "create");
                RequireRepo(auth, "africa.bsky.account", "update");
                return;
        }

        // Calls for another service, checked once it is known which.
        if (!Forwarded.Any(prefix => method.StartsWith(prefix, StringComparison.Ordinal)))
            throw Missing(method);
    }

    public static void RequireRepo(AccessCredentials auth, string collection, string action)
    {
        if (auth.Permissions?.AllowsRepo(collection, action) == false)
            throw Missing($"repo:{collection}?action={action}");
        RequireRepo(auth.Member, collection, action);
    }

    public static void RequireRepo(GroupMember? member, string collection, string action)
    {
        if (member?.MayWriteRepo(collection, action) == false)
            throw Beyond($"{action} public {collection} records");
    }

    public static void RequireRpc(AccessCredentials auth, string method, string audience)
    {
        if (auth.Permissions?.AllowsRpc(method, audience) == false)
            throw Missing($"rpc:{method}?aud={audience.Replace("#", "%23")}");
        if (auth.Member?.MayCall(method, audience) == false)
            throw Beyond($"use {method}");
    }

    public static void RequireBlob(AccessCredentials auth, string mimeType)
    {
        if (auth.Permissions?.AllowsBlob(mimeType) == false)
            throw Missing($"blob:{mimeType}");
        if (auth.Member?.MayUpload(mimeType) == false)
            throw Beyond($"upload {mimeType} files");
    }

    private static void RequireAccount(AccessCredentials auth, string attribute, bool manage)
    {
        if (auth.Member is not null)
            throw Beyond("manage its account");
        if (auth.Permissions?.AllowsAccount(attribute, manage) != false)
            return;
        if (manage)
            throw Missing($"account:{attribute}?action=manage");
        throw Missing($"account:{attribute}");
    }

    private static void RequireIdentity(AccessCredentials auth, string attribute)
    {
        if (auth.Member is not null)
            throw Beyond("manage its identity");
        if (auth.Permissions?.AllowsIdentity(attribute) == false)
            throw Missing($"identity:{attribute}");
    }

    private static XRPCError Beyond(string what) => GroupMember.Refuse("Forbidden", $"Your roles in this group don't let you {what}.");

    private static XRPCError Missing(string scope) =>
        new(ResponseType.Forbidden, new ErrorDetail("ScopeMissing", $"The session has no permission for {scope}."));
}
