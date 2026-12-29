using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Endpoints.OAuth;
using BlueNilePds.Host.Endpoints.Xrpc;
using BlueNilePds.Host.Endpoints.Xrpc.App.Bsky.Actor;
using BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Admin;
using BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Identity;
using BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Moderation;
using BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Repo;
using BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Server;
using BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Sync;
using BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Space;
using BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Temp;
using BlueNilePds.Host.Endpoints.Xrpc.Dev.Nomadlife.Blog;
using BlueNilePds.Host.Endpoints.Xrpc.Africa.Bsky;
using BlueNilePds.Host.Endpoints.Pending;
using BlueNilePds.Host.Endpoints.Xrpc.Org.Atgrp;
using BlueNilePds.Pds.Config;
using BlueNilePds.Endpoints.Xrpc.Com.Atproto.Repo;
using BlueNilePds.Endpoints.Xrpc.Com.Atproto.Sync;

namespace BlueNilePds.Host.Endpoints;

public static class EndpointRegistration
{
    public static WebApplication MapEndpoints(
        this WebApplication app,
        ServerEnvironment environment,
        ServiceConfig serviceConfig,
        IdentityConfig identityConfig)
    {
        app.MapRootEndpoints(environment, serviceConfig, identityConfig);
        app.MapErrorEndpoints();
        app.MapWellKnownEndpoints();

        app.MapOAuthTokenEndpoints();
        app.MapOAuthAuthorizeEndpoints();
        app.MapOAuthClientMetadataEndpoints();

        app.MapAdminApiEndpoints();

        var adminApi = app.MapGroup("api/admin");
        adminApi.MapPendingAdminEndpoints();
        if (environment.PDS_SPACES_ENABLED)
            adminApi.MapSpaceKemAdminEndpoints();

        var pending = app.MapGroup("api/pending");
        pending.MapPendingRegisterEndpoints();
        pending.MapPendingProfileEndpoints();
        pending.MapPendingEmailEndpoints();
        pending.MapPendingConfigEndpoints();

        var xrpc = app.MapGroup("xrpc");
        xrpc.MapHealthEndpoints();
        xrpc.MapSetAccountProfileEndpoints();

        var admin = xrpc.MapGroup("").WithTags("Admin");
        admin.MapAccountInvitesAdminEndpoints();
        admin.MapAdminDeleteAccountEndpoints();
        admin.MapDisableInviteCodesAdminEndpoints();
        admin.MapGetAccountInfoEndpoints();
        admin.MapGetAccountInfosEndpoints();
        admin.MapSearchAccountsAdminEndpoints();
        admin.MapGetInviteCodesAdminEndpoints();
        admin.MapSendEmailAdminEndpoints();
        admin.MapSubjectStatusEndpoints();
        admin.MapUpdateAccountEmailAdminEndpoints();
        admin.MapUpdateAccountHandleAdminEndpoints();
        admin.MapUpdateAccountPasswordAdminEndpoints();
        var ozone = xrpc.MapGroup("").WithTags("Ozone");
        ozone.MapOzoneProxyEndpoints();

        var identity = xrpc.MapGroup("").WithTags("Identity");
        identity.MapResolveHandleEndpoints();
        identity.MapUpdateHandleEndpoints();
        identity.MapGetRecommendedDidCredentialsEndpoints();
        identity.MapRequestPlcOperationSignatureEndpoints();
        identity.MapSignPlcOperationEndpoints();
        identity.MapSubmitPlcOperationEndpoints();

        xrpc.MapCreateReportEndpoints();

        var repo = xrpc.MapGroup("").WithTags("Repo");
        repo.MapApplyWritesEndpoints();
        repo.MapListRecordsEndpoints();
        repo.MapDescribeRepoEndpoints();
        repo.MapBlobEndpoints();
        repo.MapImportRepoEndpoints();
        repo.MapListMissingBlobsEndpoints();

        var server = xrpc.MapGroup("").WithTags("Server");
        server.MapCreateAccountEndpoints();
        server.MapCreateSessionEndpoints();
        server.MapGetSessionEndpoints();
        server.MapRefreshSessionEndpoints();
        server.MapDeleteSessionEndpoints();
        server.MapDeleteAccountEndpoints();
        server.MapDescribeServerEndpoints();
        server.MapCreateInviteCodeEndpoints();
        server.MapCreateInviteCodesEndpoints();
        server.MapGetAccountInviteCodesEndpoints();
        server.MapCheckAccountStatusEndpoints();
        server.MapActivateAccountEndpoints();
        server.MapDeactivateAccountEndpoints();
        server.MapCreateAppPasswordEndpoints();
        server.MapListAppPasswordsEndpoints();
        server.MapRevokeAppPasswordEndpoints();
        server.MapUpdateEmailEndpoints();
        server.MapConfirmEmailEndpoints();
        server.MapRequestEmailConfirmationEndpoints();
        server.MapRequestEmailUpdateEndpoints();
        server.MapRequestPasswordResetEndpoints();
        server.MapResetPasswordEndpoints();
        server.MapReserveSigningKeyEndpoints();
        if (environment.PDS_SPACES_ENABLED)
            server.MapReserveKemKeyEndpoints();
        server.MapGetServiceAuthEndpoints();

        var sync = xrpc.MapGroup("").WithTags("Sync");
        sync.MapSubscribeReposEndpoints();
        sync.MapListReposEndpoints();
        sync.MapGetRepoEndpoints();
        sync.MapGetBlocksEndpoints();
        sync.MapGetBlobEndpoints();
        sync.MapListBlobsEndpoints();
        sync.MapGetRecordEndpoints();
        sync.MapGetLatestCommitEndpoints();
        sync.MapGetRepoStatusEndpoints();

        xrpc.MapCheckSignupQueueEndpoints();
        xrpc.MapCheckHandleAvailabilityEndpoints();
        xrpc.MapGetPostEndpoints();
        xrpc.MapGetAuthorPostsEndpoints();

        var appGroup = xrpc.MapGroup("").WithTags("App");
        appGroup.MapGetPreferencesEndpoints();
        appGroup.MapPutPreferencesEndpoints();

        if (environment.PDS_SPACES_ENABLED)
        {
            xrpc.MapSpaceAuthorityEndpoints();
            xrpc.MapSpaceWriterEndpoints();
            xrpc.MapSpaceSyncEndpoints();
            xrpc.MapSpaceFederationEndpoints();
            xrpc.MapSpaceMigrationEndpoints();
            if (environment.PDS_GROUPS_ENABLED)
            {
                xrpc.MapGroupMembershipEndpoints();
                xrpc.MapGroupModerationEndpoints();
                app.MapServiceDidEndpoint(serviceConfig);
            }
        }
        else
        {
            xrpc.MapMethods("com.atproto.space.{method}", ["GET", "POST"], () => Results.NotFound());
            xrpc.MapMethods("com.atproto.memberspace.{method}", ["GET", "POST"], () => Results.NotFound());
            server.MapPost("com.atproto.server.reserveKemKey", () => Results.NotFound());
        }

        // AppViewProxy must be registered LAST — its catchall {nsid} must not override specific routes
        xrpc.MapAppViewProxyEndpoints();

        return app;
    }
}
