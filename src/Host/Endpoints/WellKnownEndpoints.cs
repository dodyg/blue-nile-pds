using System.Text.Json.Serialization;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Pds.Config;

namespace BlueNilePds.Host.Endpoints;

public static class WellKnownEndpoints
{
    public static WebApplication MapWellKnownEndpoints(this WebApplication app)
    {
        app.MapGet(".well-known/oauth-protected-resource", HandleOAuthProtectedResource);
        app.MapGet(".well-known/oauth-authorization-server", HandleOAuthAuthorizationServer);
        app.MapGet(".well-known/atproto-did", HandleAtprotoDidAsync);
        return app;
    }

    /// <summary>Other hosts look here for the services this one runs, when its DID is a did:web of its own address.</summary>
    public static void MapServiceDidEndpoint(this WebApplication app, ServiceConfig service)
    {
        if (!service.Did.StartsWith("did:web:", StringComparison.Ordinal))
            return;

        app.MapGet(".well-known/did.json", () => Results.Json(new Dictionary<string, object>
        {
            ["@context"] = new[] { "https://www.w3.org/ns/did/v1" },
            ["id"] = service.Did,
            ["service"] = new[]
            {
                new { id = "#atproto_pds", type = "AtprotoPersonalDataServer", serviceEndpoint = service.PublicUrl },
                new { id = "#atgrp", type = "AtgrpGroupHost", serviceEndpoint = service.PublicUrl }
            }
        }));
    }

    private static IResult HandleOAuthProtectedResource(
        ServiceConfig serviceConfig,
        EntrywayRelayService entrywayRelayService)
    {
        var authServer = entrywayRelayService.IsConfigured
            ? entrywayRelayService.EntrywayUrl!
            : serviceConfig.PublicUrl;

        return Results.Ok(new WellProtectedResourceResponse(
            serviceConfig.PublicUrl,
            [authServer],
            [],
            ["header"],
            "https://atproto.com"));
    }

    private static IResult HandleOAuthAuthorizationServer(
        ServiceConfig serviceConfig,
        EntrywayRelayService entrywayRelayService)
    {
        if (entrywayRelayService.IsConfigured)
        {
            return Results.Redirect(entrywayRelayService.BuildAbsoluteUrl("/.well-known/oauth-authorization-server"));
        }

        var baseUrl = serviceConfig.PublicUrl;
        return Results.Ok(new
        {
            issuer = baseUrl,
            scopes_supported = new[] { "atproto", "transition:generic", "transition:email", "transition:chat.bsky" },
            scopes_documentation = "https://atproto.com/specs/oauth",
            response_types_supported = new[] { "code" },
            response_modes_supported = new[] { "query", "fragment" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            code_challenge_methods_supported = new[] { "S256" },
            authorization_endpoint = $"{baseUrl}/oauth/authorize",
            token_endpoint = $"{baseUrl}/oauth/token",
            revocation_endpoint = $"{baseUrl}/oauth/revoke",
            pushed_authorization_request_endpoint = $"{baseUrl}/oauth/par",
            require_pushed_authorization_requests = true,
            authorization_response_iss_parameter_supported = true,
            token_endpoint_auth_methods_supported = new[] { "none", "private_key_jwt" },
            token_endpoint_auth_signing_alg_values_supported = ClientAttestationVerifier.Algorithms,
            dpop_signing_alg_values_supported = new[] { "ES256" },
            client_id_metadata_document_supported = true
        });
    }

    private static async Task<IResult> HandleAtprotoDidAsync(
        HttpContext context,
        AccountRepository accountRepository)
    {
        var host = context.Request.Host.Host;
        var acc = await accountRepository.GetAccountAsync(host);
        if (acc?.Handle == null)
        {
            return Results.NotFound("no user by that handle exists on this PDS");
        }

        return Results.Content(acc.Did);
    }

    public record WellProtectedResourceResponse(
        [property: JsonPropertyName("resource")]
        string Resource,
        [property: JsonPropertyName("authorization_servers")]
        string[] AuthorizationServers,
        [property: JsonPropertyName("scopes_supported")]
        string[] ScopesSupported,
        [property: JsonPropertyName("bearer_methods_supported")]
        string[] BearerMethodsSupported,
        [property: JsonPropertyName("resource_documentation")]
        string ResourceDocumentation);
}
