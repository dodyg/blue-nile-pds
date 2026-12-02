using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.AccountManager.Db;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BlueNilePds.Host.Services.OAuth;

public sealed class ClientAttestationVerifier(PublicMetadataClient metadata, AccountManagerDb db, TimeProvider clock)
{
    public const string TokenType = "atproto-client-attestation+jwt";
    private const int MetadataLimit = 64 * 1024;
    private static readonly string[] Algorithms = ["ES256", "ES384", "ES512", "RS256", "RS384", "RS512", "PS256", "PS384", "PS512"];

    public async Task<string?> VerifyAsync(string token, SpaceReference space, CancellationToken cancellationToken = default)
    {
        if (token.Length > 16384)
            return null;

        try
        {
            var jwt = new JsonWebToken(token);
            var clientId = jwt.Issuer;
            var audience = space.Authority + "#atproto_pds";
            if (jwt.Typ != TokenType || string.IsNullOrEmpty(jwt.Kid) || !Algorithms.Contains(jwt.Alg) ||
                string.IsNullOrEmpty(jwt.Id) || jwt.Id.Length > 256 || jwt.Subject != clientId ||
                !jwt.Audiences.SequenceEqual([audience]) || jwt.TryGetHeaderValue<JsonElement>("crit", out _) ||
                !Uri.TryCreate(clientId, UriKind.Absolute, out var uri) || !PublicMetadataClient.IsPublicHttps(uri))
                return null;

            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (!jwt.TryGetPayloadValue<long>("iat", out var issued) || !jwt.TryGetPayloadValue<long>("exp", out var expires) ||
                issued < now - 65 || issued > now + 5 || expires <= now - 5 || expires <= issued || expires - issued > 60)
                return null;

            var key = await ResolveKeyAsync(uri, clientId, jwt.Kid, jwt.Alg, cancellationToken);
            now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (key is null || expires <= now - 5)
                return null;

            var validation = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
            {
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                TryAllIssuerSigningKeys = false,
                ValidAlgorithms = [jwt.Alg],
                ValidTypes = [TokenType],
                ValidIssuer = clientId,
                ValidAudience = audience,
                IgnoreTrailingSlashWhenValidatingAudience = false,
                ValidateLifetime = true,
                LifetimeValidator = (notBefore, _, _, _) =>
                    notBefore is null || new DateTimeOffset(notBefore.Value).ToUnixTimeSeconds() <= now + 5
            });
            if (!validation.IsValid)
                return null;

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM space_attestation_replay WHERE Expires <= {now - 5}", cancellationToken);
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO space_attestation_replay (ClientId, TokenId, Expires) VALUES ({clientId}, {jwt.Id}, {expires}) ON CONFLICT (ClientId, TokenId) DO NOTHING",
                cancellationToken);
            return inserted == 1 ? clientId : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is JsonException or SecurityTokenException or HttpRequestException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private async Task<JsonWebKey?> ResolveKeyAsync(Uri uri, string clientId, string kid, string algorithm,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await metadata.GetAsync(uri, MetadataLimit, cancellationToken));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Read(root, "client_id") != clientId ||
            Read(root, "token_endpoint_auth_method") != "private_key_jwt")
            return null;

        var declared = Read(root, "token_endpoint_auth_signing_alg");
        if (declared is not null && algorithm != declared)
            return null;

        var hasInline = root.TryGetProperty("jwks", out var inline);
        var hasRemote = root.TryGetProperty("jwks_uri", out var remote);
        if (hasInline == hasRemote)
            return null;

        if (hasInline)
            return FindKey(inline, kid, algorithm);

        if (remote.ValueKind != JsonValueKind.String || !Uri.TryCreate(remote.GetString(), UriKind.Absolute, out var jwksUri))
            return null;

        using var jwks = JsonDocument.Parse(await metadata.GetAsync(jwksUri, MetadataLimit, cancellationToken));
        return FindKey(jwks.RootElement, kid, algorithm);
    }

    private static JsonWebKey? FindKey(JsonElement set, string kid, string algorithm)
    {
        if (set.ValueKind != JsonValueKind.Object || !set.TryGetProperty("keys", out var keys) ||
            keys.ValueKind != JsonValueKind.Array)
            return null;

        var match = keys.EnumerateArray().Where(key => key.ValueKind == JsonValueKind.Object && Read(key, "kid") == kid)
            .Take(2).ToArray();
        if (match.Length != 1)
            return null;

        var key = new JsonWebKey(match[0].GetRawText());
        var expectedKty = algorithm.StartsWith("ES", StringComparison.Ordinal) ? "EC" : "RSA";
        if (key.Kty != expectedKty || key.Alg is { Length: > 0 } && key.Alg != algorithm ||
            key.Use is { Length: > 0 } && key.Use != "sig" ||
            key.KeyOps.Count > 0 && !key.KeyOps.Contains("verify") ||
            !string.IsNullOrEmpty(key.D))
            return null;

        return key;
    }

    private static string? Read(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
}
