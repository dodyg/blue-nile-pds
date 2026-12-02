using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Pds.Config;
using Microsoft.AspNetCore.WebUtilities;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.OAuth;

public static class OAuthAuthorizeEndpoints
{
    public static WebApplication MapOAuthAuthorizeEndpoints(this WebApplication app)
    {
        app.MapGet("oauth/authorize", AuthorizeAsync);
        app.MapPost("oauth/authorize/consent", Consent).WithMetadata(new AccessStandardAttribute());
        return app;
    }

    private static async Task<IResult> AuthorizeAsync(
        HttpContext context,
        OAuthSessionStore sessionStore, SpacePermissionResolver spacePermissions,
        AccountRepository accountRepository,
        ServiceConfig serviceConfig,
        SecretsConfig secretsConfig,
        ServerEnvironment serverEnvironment,
        EntrywayRelayService entrywayRelayService,
        ILogger<Program> logger,
        string? client_id,
        string? redirect_uri,
        string? scope,
        string? state,
        string? code_challenge,
        string? code_challenge_method,
        string? login_hint,
        string? prompt,
        string? response_type)
    {
        var trustedClientIds = new HashSet<string>(serverEnvironment.PDS_OAUTH_TRUSTED_CLIENTS, StringComparer.Ordinal);

        if (entrywayRelayService.IsConfigured)
        {
            return Results.Redirect(entrywayRelayService.BuildAbsoluteUrl($"/oauth/authorize{context.Request.QueryString}"));
        }

        if (string.IsNullOrWhiteSpace(client_id))
            return Results.BadRequest(new { error = "invalid_request", error_description = "client_id is required" });
        if (string.IsNullOrWhiteSpace(redirect_uri))
            return Results.BadRequest(new { error = "invalid_request", error_description = "redirect_uri is required" });

        var allowedUris = new HashSet<string>(serverEnvironment.PDS_OAUTH_ALLOWED_REDIRECT_URIS, StringComparer.OrdinalIgnoreCase);
        if (allowedUris.Count > 0 && !allowedUris.Contains(redirect_uri))
            return Results.BadRequest(new { error = "invalid_request", error_description = "redirect_uri is not registered" });
        if (string.IsNullOrWhiteSpace(code_challenge))
            return Results.BadRequest(new { error = "invalid_request", error_description = "code_challenge is required (PKCE)" });
        if (response_type != "code")
            return Results.BadRequest(new { error = "unsupported_response_type", error_description = "Only 'code' response type is supported" });

        scope ??= "atproto";
        ResolvedSpacePermissions permissions;
        try
        {
            permissions = await spacePermissions.ResolveAsync(scope, context.RequestAborted);
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            return Results.BadRequest(new { error = "invalid_scope", error_description = "Could not resolve a requested permission" });
        }

        code_challenge_method ??= "S256";
        if (code_challenge_method != "S256")
            return Results.BadRequest(new { error = "invalid_request", error_description = "Only S256 code_challenge_method is supported" });

        var auth = sessionStore.CreateAuthorization(
            client_id, redirect_uri, scope, state ?? "",
            code_challenge, code_challenge_method, login_hint, permissions);

        var verifier = context.Request.Headers["Authorization"].FirstOrDefault();
        string? did = null;
        if (!string.IsNullOrWhiteSpace(verifier))
        {
            try
            {
                var authVerifier = context.RequestServices.GetRequiredService<AuthVerifier>();
                var accessOutput = await authVerifier.AccessStandardAsync(context);
                did = accessOutput.AccessCredentials.Did;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "OAuth auth verification failed during authorize");
            }
        }

        var isTrustedClient = trustedClientIds.Contains(client_id);
        if ((!isTrustedClient || permissions.RequiresConsent) && string.Equals(prompt, "none", StringComparison.Ordinal))
        {
            return Results.BadRequest(new
            {
                error = "consent_required",
                error_description = "This request requires interactive consent"
            });
        }

        if (did != null && isTrustedClient && !permissions.RequiresConsent)
        {
            var oauthCode = sessionStore.IssueCode(auth.Id, did, scope);
            var redirectParams = new Dictionary<string, string?>
            {
                ["code"] = oauthCode.Code,
                ["state"] = state,
                ["iss"] = serviceConfig.PublicUrl
            };
            var redirectUrl = QueryHelpers.AddQueryString(redirect_uri, redirectParams);
            return Results.Redirect(redirectUrl);
        }

        return Results.Ok(new
        {
            authorization_id = auth.Id,
            client_id = auth.ClientId,
            scope = auth.Scope,
            space_permissions = permissions.Grants,
            permission_sets = permissions.Sets,
            login_hint = auth.LoginHint
        });
    }

    private static IResult Consent(
        HttpContext context,
        OAuthSessionStore sessionStore,
        ServiceConfig serviceConfig,
        EntrywayRelayService entrywayRelayService,
        ConsentRequest request)
    {
        if (entrywayRelayService.IsConfigured)
        {
            return Results.NotFound();
        }

        var authSession = sessionStore.GetAuthorization(request.AuthorizationId);
        if (authSession == null)
            throw new XRPCError(new InvalidRequestErrorDetail("Invalid or expired authorization"));

        var accessOutput = context.GetAuthOutput();
        var did = accessOutput.AccessCredentials.Did;

        var requestsSpaceAccess = authSession.SpacePermissions?.RequiresConsent == true;
        if (requestsSpaceAccess && (!request.ApproveSpacePermissions ||
            accessOutput.AccessCredentials.Scope != AuthVerifier.ScopeMap[AuthVerifier.AuthScope.Access] ||
            !string.Equals(context.Request.Headers.Authorization.ToString().Split(' ', 2)[0], "Bearer", StringComparison.OrdinalIgnoreCase)))
            return Results.BadRequest(new { error = "consent_required", error_description = "Spaces permissions require explicit account consent" });

        var oauthCode = sessionStore.IssueCode(authSession.Id, did, authSession.Scope);

        var redirectParams = new Dictionary<string, string?>
        {
            ["code"] = oauthCode.Code,
            ["state"] = authSession.State,
            ["iss"] = serviceConfig.PublicUrl
        };
        var redirectUrl = QueryHelpers.AddQueryString(authSession.RedirectUri, redirectParams);
        return Results.Ok(new { redirect = redirectUrl });
    }
}

public record ConsentRequest(string AuthorizationId, bool ApproveSpacePermissions = false);
