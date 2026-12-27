using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Config;
using Microsoft.AspNetCore.WebUtilities;

namespace BlueNilePds.Host.Services.OAuth;

/// <summary>A sign-in under way at someone's own server.</summary>
public sealed record PendingSignIn(string RequestUri, string ClientId, string Did, string Issuer, Uri TokenEndpoint, Uri? RevocationEndpoint, string Verifier, ECDsa Key,
    string? Nonce, string Browser, DateTimeOffset Expires);

/// <summary>Kept in memory: a restart only means that someone who is signing in has to start again.</summary>
public sealed class PendingSignIns
{
    private const int Limit = 10_000;
    private readonly ConcurrentDictionary<string, PendingSignIn> _items = new(StringComparer.Ordinal);

    public void Add(string state, PendingSignIn item, DateTimeOffset now)
    {
        foreach (var (key, old) in _items)
        {
            if (old.Expires <= now)
                _items.TryRemove(key, out _);
        }
        if (_items.Count >= Limit)
            throw new PersonalSignInException("Too many people are signing in right now. Try again in a few minutes.");
        _items[state] = item;
    }

    public PendingSignIn? Take(string state, string? browser, DateTimeOffset now)
    {
        // The browser that started it is the only one that may finish it, so a link can't sign anyone in as somebody else.
        if (browser is null || !_items.TryGetValue(state, out var item) || item.Expires <= now ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(item.Browser), Encoding.ASCII.GetBytes(DpopVerifier.Hash(browser))))
            return null;
        return _items.TryRemove(state, out _) ? item : null;
    }
}

public sealed class PersonalSignInException(string message) : Exception(message);

/// <summary>
/// Finds out who someone from another server is, as an OAuth client of that server. It only asks for the atproto scope, which proves the
/// account and allows nothing, and gives the session back at once.
/// </summary>
public sealed class PersonalSignIn(PendingSignIns pending, PublicMetadataClient http, HttpClient plain, SpaceAuthorizationService identities, IBskyAppViewConfig appView,
    ServiceConfig service, TimeProvider clock)
{
    public const string MetadataPath = "/oauth-client-metadata.json";
    public const string CallbackPath = "/oauth/authorize/callback";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private string ClientId => service.PublicUrl + MetadataPath;

    public object Metadata(string name) => new
    {
        client_id = ClientId, client_name = name, client_uri = service.PublicUrl, redirect_uris = new[] { service.PublicUrl + CallbackPath }, scope = "atproto",
        grant_types = new[] { "authorization_code" }, response_types = new[] { "code" }, application_type = "web", token_endpoint_auth_method = "none", dpop_bound_access_tokens = true
    };

    /// <summary>Where to send the person, and a secret for their browser to bring back.</summary>
    public async Task<(string Location, string Browser)> StartAsync(string identifier, string requestUri, string clientId, CancellationToken ct)
    {
        if (!service.PublicUrl.StartsWith("https://", StringComparison.Ordinal))
            throw new PersonalSignInException("This server has no public address, so it can't sign in accounts from other servers.");

        try
        {
            var did = await ResolveAsync(identifier, ct) ?? throw new PersonalSignInException($"There is no account called {identifier}.");
            var document = await identities.ResolveDidAsync(did, true, ct);
            var home = document is null ? null : DidDoc.GetPdsEndpoint(document);
            if (!Uri.TryCreate(home, UriKind.Absolute, out var server) || !PublicMetadataClient.IsPublicHttps(server))
                throw new PersonalSignInException($"The server of {identifier} can't be reached.");

            using var resource = JsonDocument.Parse(await http.GetAsync(new Uri(server, "/.well-known/oauth-protected-resource"), 64 * 1024, ct));
            if (!resource.RootElement.TryGetProperty("authorization_servers", out var servers) || servers.ValueKind != JsonValueKind.Array || servers.GetArrayLength() != 1)
                throw new JsonException("Expected one authorization server.");
            var issuer = servers[0].GetString()!;
            using var metadata = JsonDocument.Parse(await http.GetAsync(new Uri(new Uri(issuer), "/.well-known/oauth-authorization-server"), 64 * 1024, ct));
            var root = metadata.RootElement;
            if (root.GetProperty("issuer").GetString() != issuer)
                throw new JsonException("The authorization server names another issuer.");

            Uri? revocation = null;
            if (root.TryGetProperty("revocation_endpoint", out var revoke) && revoke.ValueKind == JsonValueKind.String)
                revocation = new Uri(revoke.GetString()!);
            var (state, verifier, browser) = (NewSecret(), NewSecret(), NewSecret());
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var (answer, nonce) = await PostAsync(new Uri(root.GetProperty("pushed_authorization_request_endpoint").GetString()!), new()
            {
                ["client_id"] = ClientId, ["redirect_uri"] = service.PublicUrl + CallbackPath, ["response_type"] = "code", ["scope"] = "atproto", ["state"] = state,
                ["code_challenge"] = DpopVerifier.Hash(verifier), ["code_challenge_method"] = "S256", ["login_hint"] = identifier
            }, key, null, ct);

            pending.Add(state, new PendingSignIn(requestUri, clientId, did, issuer, new Uri(root.GetProperty("token_endpoint").GetString()!), revocation, verifier, key, nonce,
                DpopVerifier.Hash(browser), clock.GetUtcNow() + Lifetime), clock.GetUtcNow());
            var location = QueryHelpers.AddQueryString(root.GetProperty("authorization_endpoint").GetString()!, new Dictionary<string, string?>
            {
                ["client_id"] = ClientId, ["request_uri"] = answer.GetProperty("request_uri").GetString()
            });
            if (!PublicMetadataClient.IsPublicHttps(new Uri(location)))
                throw new JsonException("Expected a public sign-in page.");
            return (location, browser);
        }
        catch (Exception e) when (IsFailure(e, ct))
        {
            throw new PersonalSignInException($"The server of {identifier} can't sign you in right now.");
        }
    }

    public PendingSignIn? Take(IQueryCollection query, string? browser) => pending.Take(query["state"].ToString(), browser, clock.GetUtcNow());

    /// <summary>The account that signed in, or null when the person cancelled.</summary>
    public async Task<string?> FinishAsync(PendingSignIn item, IQueryCollection query, CancellationToken ct)
    {
        using var key = item.Key;
        if (query["iss"] != item.Issuer)
            throw new PersonalSignInException("Another server answered than the one you were sent to.");
        if (query["code"].ToString() is not { Length: > 0 } code)
            return null;

        try
        {
            var (session, nonce) = await PostAsync(item.TokenEndpoint, new()
            {
                ["grant_type"] = "authorization_code", ["client_id"] = ClientId, ["code"] = code, ["code_verifier"] = item.Verifier, ["redirect_uri"] = service.PublicUrl + CallbackPath
            }, key, item.Nonce, ct);
            if (item.RevocationEndpoint is not null)
            {
                try
                {
                    await PostAsync(item.RevocationEndpoint, new() { ["client_id"] = ClientId, ["token"] = session.GetProperty("access_token").GetString()! }, key, nonce, ct);
                }
                catch (Exception e) when (IsFailure(e, ct))
                {
                    // It allows nothing and is thrown away here.
                }
            }

            // A server can only vouch for its own accounts, and this one was found through the account's identity document.
            if (session.GetProperty("sub").GetString() != item.Did || !session.GetProperty("scope").GetString()!.Split(' ').Contains("atproto"))
                throw new PersonalSignInException("You signed in with another account than the one you named.");
            // Whoever may act for a group in some app isn't the group.
            if (session.TryGetProperty("member", out _))
                throw new PersonalSignInException("That account is a group. Sign in with your own account.");
            return item.Did;
        }
        catch (Exception e) when (IsFailure(e, ct))
        {
            throw new PersonalSignInException("Your server didn't confirm the sign-in.");
        }
    }

    private async Task<(JsonElement Body, string? Nonce)> PostAsync(Uri uri, Dictionary<string, string> form, ECDsa key, string? nonce, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var (accepted, body, next) = await http.PostFormAsync(uri, form, Proof(key, uri, nonce), ct);
            JsonElement value = default;
            if (body.Length > 0)
                value = JsonSerializer.Deserialize<JsonElement>(body);
            if (accepted)
                return (value, next ?? nonce);
            if (attempt > 0 || next is null || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("error", out var error) || error.GetString() != "use_dpop_nonce")
                throw new HttpRequestException("The authorization server refused the request.");
            nonce = next;
        }
    }

    private string Proof(ECDsa key, Uri uri, string? nonce)
    {
        var point = key.ExportParameters(false).Q;
        var claims = new Dictionary<string, object>
        {
            ["jti"] = NewSecret(), ["htm"] = "POST", ["htu"] = uri.GetLeftPart(UriPartial.Path), ["iat"] = clock.GetUtcNow().ToUnixTimeSeconds()
        };
        if (nonce is not null)
            claims["nonce"] = nonce;
        var head = JsonSerializer.SerializeToUtf8Bytes(new
        {
            typ = "dpop+jwt", alg = "ES256", jwk = new { kty = "EC", crv = "P-256", x = Jose.Base64Url.Encode(point.X!), y = Jose.Base64Url.Encode(point.Y!) }
        });
        var text = Jose.Base64Url.Encode(head) + "." + Jose.Base64Url.Encode(JsonSerializer.SerializeToUtf8Bytes(claims));
        return text + "." + Jose.Base64Url.Encode(key.SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256));
    }

    private async Task<string?> ResolveAsync(string identifier, CancellationToken ct)
    {
        if (AuthorityPolicy.IsDid(identifier))
            return identifier;
        if (appView is not BskyAppViewConfig config || identifier.Contains('@') || !identifier.Contains('.'))
            return null;

        using var response = await plain.GetAsync($"{config.Url}/xrpc/com.atproto.identity.resolveHandle?handle={Uri.EscapeDataString(identifier)}", ct);
        if (!response.IsSuccessStatusCode)
            return null;
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (body.RootElement.TryGetProperty("did", out var did) && did.GetString() is { } value && AuthorityPolicy.IsDid(value))
            return value;
        return null;
    }

    private static bool IsFailure(Exception e, CancellationToken ct) => SpaceAuthorizationService.IsResolutionFailure(e, ct) || !ct.IsCancellationRequested &&
        e is HttpRequestException or JsonException or UriFormatException or KeyNotFoundException or InvalidOperationException or OperationCanceledException;

    private static string NewSecret() => Jose.Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
}
