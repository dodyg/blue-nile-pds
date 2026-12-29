using System.Text.Json;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.Config;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BlueNilePds.Host.Services.OAuth;

public sealed class OAuthException(string error, string description, int status = StatusCodes.Status400BadRequest) : Exception(description)
{
    public string Error { get; } = error;
    public int Status { get; } = status;
}

public sealed record OAuthClient(string Id, string? Name, bool IsNative, bool IsLoopback, bool IsConfidential, bool MayRefresh, string[] RedirectUris, HashSet<string> Scopes)
{
    public bool AllowsRedirect(string redirect)
    {
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var uri) || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0 || redirect.Contains('#'))
            return false;

        if (IsLoopback)
            return IsLoopbackAddress(uri) && RedirectUris.Any(declared => Uri.TryCreate(declared, UriKind.Absolute, out var other) &&
                IsLoopbackAddress(other) && other.Host == uri.Host && other.PathAndQuery == uri.PathAndQuery);

        if (!RedirectUris.Contains(redirect, StringComparer.Ordinal))
            return false;

        var client = new Uri(Id);
        if (uri.Scheme == Uri.UriSchemeHttps)
            return !IsNative || uri.Authority == client.Authority;

        var scheme = string.Join('.', client.Host.Split('.').Reverse());
        return IsNative && uri.Scheme == scheme && redirect.StartsWith(scheme + ":/", StringComparison.Ordinal) && !redirect.StartsWith(scheme + "://", StringComparison.Ordinal);
    }

    private static bool IsLoopbackAddress(Uri uri) => uri.Scheme == Uri.UriSchemeHttp && uri.Host is "127.0.0.1" or "[::1]";
}

/// <summary>Reads what an app says about itself at its client_id, and checks the key of an app that has one (https://atproto.com/specs/oauth).</summary>
public sealed class OAuthClients(PublicMetadataClient metadata, ClientAttestationVerifier keys, AccountManagerDb db, IMemoryCache cache, TimeProvider clock,
    ServerEnvironment environment, ServiceConfig service)
{
    private const string AssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

    public bool IsTrusted(OAuthClient client) => environment.PDS_OAUTH_TRUSTED_CLIENTS.Contains(client.Id, StringComparer.Ordinal);

    public async Task<OAuthClient> GetAsync(string? clientId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(clientId) || clientId.Length > 2048 || !Uri.TryCreate(clientId, UriKind.Absolute, out var uri))
            throw Invalid("Expected a client_id that is a URL.");
        if (uri.Scheme == Uri.UriSchemeHttp)
            return ReadLoopback(clientId, uri);
        if (!PublicMetadataClient.IsPublicHttps(uri) || !uri.IsDefaultPort || uri.AbsolutePath == "/" || uri.AbsoluteUri != clientId)
            throw Invalid("Expected a client_id that is a public https URL with a path and no port.");

        var cacheKey = "oauth-client:" + clientId;
        if (cache.TryGetValue(cacheKey, out OAuthClient? cached))
            return cached!;

        OAuthClient client;
        try
        {
            using var document = JsonDocument.Parse(await metadata.GetAsync(uri, 64 * 1024, ct));
            client = Read(clientId, document.RootElement);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw Invalid("The app's client metadata can't be read.");
        }

        return cache.Set(cacheKey, client, TimeSpan.FromMinutes(10));
    }

    private static OAuthClient Read(string clientId, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || Text(root, "client_id") != clientId)
            throw Invalid("The client metadata names another client_id.");
        if (!root.TryGetProperty("dpop_bound_access_tokens", out var bound) || bound.ValueKind != JsonValueKind.True)
            throw Invalid("The client metadata must set dpop_bound_access_tokens.");

        var grants = List(root, "grant_types");
        if (!grants.Contains("authorization_code") || !List(root, "response_types").Contains("code"))
            throw Invalid("The client metadata must allow the authorization code flow.");

        var method = Text(root, "token_endpoint_auth_method") ?? "none";
        if (method is not ("none" or "private_key_jwt"))
            throw Invalid("The client metadata names an unsupported token_endpoint_auth_method.");

        var type = Text(root, "application_type") ?? "web";
        var scopes = (Text(root, "scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (type is not ("web" or "native") || !scopes.Contains("atproto"))
            throw Invalid("The client metadata needs a known application_type and the atproto scope.");

        return new OAuthClient(clientId, Text(root, "client_name"), type == "native", false, method == "private_key_jwt", grants.Contains("refresh_token"),
            List(root, "redirect_uris"), scopes);
    }

    // An app under development, which describes itself in the client_id.
    private static OAuthClient ReadLoopback(string clientId, Uri uri)
    {
        if (uri.Host != "localhost" || !uri.IsDefaultPort || uri.AbsolutePath != "/" || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 ||
            clientId.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase))
            throw Invalid("The only http client_id allowed is http://localhost, without a port or path.");

        var query = new QueryCollection(QueryHelpers.ParseQuery(uri.Query));
        if (query.Keys.Any(name => name is not ("redirect_uri" or "scope")) || query["scope"].Count > 1)
            throw Invalid("The client_id has unknown parameters.");

        var redirects = query["redirect_uri"].OfType<string>().ToArray();
        if (redirects.Length == 0)
            redirects = ["http://127.0.0.1/", "http://[::1]/"];
        var scope = query["scope"].ToString();
        if (scope.Length == 0)
            scope = "atproto";
        return new OAuthClient(clientId, null, true, true, false, true, redirects, scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>Returns the key a confidential client proved it holds, or null for a public client.</summary>
    public async Task<string?> AuthenticateAsync(OAuthClient client, IFormCollection form, CancellationToken ct)
    {
        if (!client.IsConfidential)
            return null;

        var token = form["client_assertion"].ToString();
        if (form["client_assertion_type"] != AssertionType || token.Length is 0 or > 16384)
            throw Unauthenticated("Expected a client assertion.");

        try
        {
            var jwt = new JsonWebToken(token);
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (string.IsNullOrEmpty(jwt.Kid) || !ClientAttestationVerifier.Algorithms.Contains(jwt.Alg) || jwt.Id is not { Length: > 0 and <= 256 } ||
                jwt.TryGetHeaderValue<JsonElement>("crit", out _) || !jwt.TryGetPayloadValue<long>("iat", out var issued) || issued > now + 30 || issued < now - 300 ||
                jwt.TryGetPayloadValue<long>("exp", out var expires) && expires < now - 5)
                throw Unauthenticated("The client assertion is malformed or expired.");

            var key = await keys.ResolveKeyAsync(new Uri(client.Id), client.Id, jwt.Kid, jwt.Alg, ct) ??
                throw Unauthenticated("The client assertion's key isn't in the client metadata.");
            var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
            {
                RequireSignedTokens = true,
                RequireExpirationTime = false,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                TryAllIssuerSigningKeys = false,
                ValidAlgorithms = [jwt.Alg],
                ValidIssuer = client.Id,
                ValidAudience = service.PublicUrl,
                IgnoreTrailingSlashWhenValidatingAudience = false,
                ValidateLifetime = false
            });
            if (!result.IsValid || jwt.Subject != client.Id)
                throw Unauthenticated("The client assertion isn't valid for this server.");
            if (!await SpaceAssertionReplay.TryConsumeAsync(db, "oauth-client:" + client.Id, jwt.Id, issued + 330, clock, ct))
                throw Unauthenticated("The client assertion was already used.");
            return $"{jwt.Kid} {jwt.Alg} {Jose.Base64Url.Encode(key.ComputeJwkThumbprint())}";
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or SecurityTokenException or ArgumentException or FormatException or OperationCanceledException &&
            !ct.IsCancellationRequested)
        {
            throw Unauthenticated("The client assertion can't be checked.");
        }
    }

    private static string? Text(JsonElement item, string name)
    {
        if (item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            return value.GetString();
        return null;
    }

    private static string[] List(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        return value.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.String).Select(entry => entry.GetString()!).ToArray();
    }

    private static OAuthException Invalid(string description) => new("invalid_client_metadata", description);
    private static OAuthException Unauthenticated(string description) => new("invalid_client", description, StatusCodes.Status401Unauthorized);
}
