using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Services;

public sealed class SpaceFederationProof(SpaceAuthorizationService authorization, TimeProvider clock)
{
    public async Task<string> VerifyAsync(string header, string issuer, string method, CancellationToken ct)
    {
        var claims = Parse(header);
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (claims is null || !AuthorityPolicy.IsDid(issuer) || claims.Issuer != issuer || claims.Method != method ||
            claims.Expires <= now || claims.Expires > now + 3600 ||
            claims.Issued is { } issued && (issued > now + 5 || issued >= claims.Expires))
            throw Invalid();

        await VerifySignatureAsync(claims, ct);
        return claims.Audience;
    }

    /// <summary>Returns the account that made this call through its own PDS.</summary>
    public async Task<string> VerifyCallerAsync(string header, string host, string method, CancellationToken ct)
    {
        var claims = Parse(header) ?? throw Refused("BadJwt", "Expected a service token.");
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (claims.Expires <= now)
            throw Refused("JwtExpired", "The service token has expired.");
        if (claims.Audience != host && claims.Audience != host + "#atgrp")
            throw Refused("BadJwtAudience", "The service token is for another service.");
        if (claims.Method != method)
            throw Refused("BadJwtLexiconMethod", "The service token is for another method.");
        if (!AuthorityPolicy.IsDid(claims.Issuer))
            throw Refused("BadJwtIss", "The service token was not signed by an account.");
        if (claims.Expires > now + 3600 || claims.Issued is { } issued && (issued > now + 5 || issued >= claims.Expires))
            throw Invalid();

        await VerifySignatureAsync(claims, ct);
        return claims.Issuer;
    }

    private async Task VerifySignatureAsync(Claims claims, CancellationToken ct)
    {
        var issuer = claims.Issuer;
        var key = await authorization.ResolveSigningKeyAsync(issuer, false, ct);
        if (VerifySignature(key, claims))
            return;

        var fresh = await authorization.ResolveSigningKeyAsync(issuer, true, ct);
        if (fresh == key || !VerifySignature(fresh, claims))
            throw Invalid();
    }

    private static Claims? Parse(string header)
    {
        const string bearer = "Bearer ";
        if (header.Length > 16384 || !header.StartsWith(bearer, StringComparison.OrdinalIgnoreCase))
            return null;
        var parts = header[bearer.Length..].Split('.', 4);
        if (parts.Length != 3 || parts.Any(part => part.Length == 0 ||
            part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))))
            return null;
        try
        {
            using var metadata = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            var h = metadata.RootElement;
            var p = payload.RootElement;
            if (!UniqueMap(h) || !UniqueMap(p) || h.TryGetProperty("crit", out _) ||
                Read(h, "alg") is not ("ES256" or "ES256K") ||
                h.TryGetProperty("typ", out _) && Read(h, "typ") != "JWT" ||
                !p.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64(out var expires) ||
                Read(p, "iss") is not { } issuer || Read(p, "aud") is not { } audience || Read(p, "lxm") is not { } method)
                return null;

            long? issued = null;
            if (p.TryGetProperty("iat", out var iat))
            {
                if (iat.ValueKind != JsonValueKind.Number || !iat.TryGetInt64(out var time))
                    return null;
                issued = time;
            }
            return new(issuer, audience, method, expires, issued, Read(h, "alg")!,
                Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]));
        }
        catch (Exception e) when (e is FormatException or ArgumentException or JsonException)
        {
            return null;
        }
    }

    private static bool VerifySignature(string? key, Claims claims)
    {
        if (key is null || claims.Signature.Length != 64)
            return false;
        try
        {
            return claims.Algorithm == "ES256"
                ? P256Keys.VerifySignature(key, claims.Input, claims.Signature)
                : Verify.VerifySignature(key, claims.Input, claims.Signature, null, claims.Algorithm);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or CryptographicException)
        {
            return false;
        }
    }

    private static bool UniqueMap(JsonElement value)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        return value.ValueKind == JsonValueKind.Object && value.EnumerateObject().All(property => fields.Add(property.Name));
    }

    private static string? Read(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static XRPCError Refused(string error, string detail) => new(ResponseType.AuthRequired, new ErrorDetail(error, detail));

    private static XRPCError Invalid() => new(new InvalidTokenErrorDetail("Invalid Spaces service authorization."));

    private sealed record Claims(string Issuer, string Audience, string Method, long Expires, long? Issued,
        string Algorithm, byte[] Input, byte[] Signature);
}
