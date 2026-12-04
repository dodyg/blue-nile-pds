using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueNilePds.Core.Crypto;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public sealed partial class SpaceCredentialVerifier(TimeProvider clock)
{
    public const int MaxTokenIdLength = 512;
    private const string Scheme = "Atproto-Space-Credential";
    private const string Components = "\"authorization\" \"atproto-space-audience\"";
    private const string Tag = "atproto-space-credential";

    public async Task<SpaceCredential?> VerifyRequestAsync(string authorization, string audience, string signatureInput,
        string signature, SpaceReference expectedSpace, string expectedAudience,
        Func<string, bool, CancellationToken, Task<string?>> resolveSigningKey,
        Func<SpaceReference, string, CancellationToken, Task<bool>> isRevoked,
        CancellationToken cancellationToken = default)
    {
        if (audience != expectedAudience || authorization.Length > 16384 ||
            !authorization.StartsWith(Scheme + " ", StringComparison.OrdinalIgnoreCase))
            return null;

        var token = authorization[(Scheme.Length + 1)..];
        var parsed = ParseToken(token, "atproto-space-credential+jwt");
        if (parsed is null || parsed.Issuer != expectedSpace.Authority ||
            parsed.Subject != expectedSpace.ToString() || parsed.Audience is not null || parsed.Holder is null ||
            !VerifyRequestSignature(authorization, audience, signatureInput, signature, parsed.Holder) ||
            !await VerifyIssuerAsync(parsed, resolveSigningKey, cancellationToken) ||
            await isRevoked(expectedSpace, parsed.Id, cancellationToken))
            return null;

        return new SpaceCredential(expectedSpace, parsed.Holder, parsed.Id, parsed.Expires);
    }

    public async Task<string?> VerifyDelegationAsync(string token, SpaceReference expectedSpace,
        Func<string, bool, CancellationToken, Task<string?>> resolveSigningKey,
        Func<string, string, long, CancellationToken, Task<bool>> consumeOnce,
        CancellationToken cancellationToken = default)
    {
        var parsed = ParseToken(token, "atproto-space-delegation+jwt");
        if (parsed is null || !SpaceReference.IsDid(parsed.Issuer) ||
            parsed.Id.Length > 256 || parsed.Subject != expectedSpace.ToString() || parsed.Audience != expectedSpace.Authority + "#atproto_pds" ||
            !await VerifyIssuerAsync(parsed, resolveSigningKey, cancellationToken) ||
            !await consumeOnce(parsed.Issuer, parsed.Id, parsed.Expires, cancellationToken))
            return null;

        return parsed.Issuer;
    }

    private Token? ParseToken(string raw, string expectedType)
    {
        if (raw.Length > 16384)
            return null;

        var parts = raw.Split('.', 4);
        if (parts.Length != 3 || parts.Any(part => part.Length == 0 || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
            return null;

        try
        {
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            var h = header.RootElement;
            var p = payload.RootElement;
            if (h.ValueKind != JsonValueKind.Object || p.ValueKind != JsonValueKind.Object ||
                HasDuplicateNames(h) || HasDuplicateNames(p) || GetString(h, "typ") != expectedType ||
                GetString(h, "kid") != "#atproto" || h.TryGetProperty("crit", out _) ||
                GetString(h, "alg") is not ("ES256" or "ES256K") ||
                !p.TryGetProperty("iat", out var iat) || iat.ValueKind != JsonValueKind.Number || !iat.TryGetInt64(out var issued) ||
                !p.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64(out var expires))
                return null;

            var issuer = GetString(p, "iss");
            var subject = GetString(p, "sub");
            var id = GetString(p, "jti");
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (string.IsNullOrEmpty(issuer) || string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(id) || id.Length > MaxTokenIdLength ||
                issued < 0 || issued > now + 5 || expires <= now - 5 || expires <= issued || expires - issued > 3600)
                return null;

            var holder = p.TryGetProperty("cnf", out var cnf) && cnf.ValueKind == JsonValueKind.Object &&
                !HasDuplicateNames(cnf) ? GetString(cnf, "kid") : null;
            if (p.TryGetProperty("aud", out var aud) && aud.ValueKind != JsonValueKind.String)
                return null;

            return new Token(issuer, subject, id, expires, holder, GetString(p, "aud"), GetString(h, "alg")!,
                Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static async Task<bool> VerifyIssuerAsync(Token token,
        Func<string, bool, CancellationToken, Task<string?>> resolve, CancellationToken cancellationToken)
    {
        var key = await resolve(token.Issuer, false, cancellationToken);
        if (VerifyTokenSignature(key, token))
            return true;

        var fresh = await resolve(token.Issuer, true, cancellationToken);
        return fresh != key && VerifyTokenSignature(fresh, token);
    }

    private static bool VerifyTokenSignature(string? key, Token token)
    {
        if (key is null || token.Signature.Length != 64)
            return false;

        return token.Algorithm == "ES256"
            ? VerifyP256(key, token.Input, token.Signature)
            : VerifySecp256k1(key, token.Input, token.Signature);
    }

    private static bool VerifySecp256k1(string key, byte[] input, byte[] signature)
    {
        try
        {
            return Verify.VerifySignature(key, input, signature, null, "ES256K");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or CryptographicException)
        {
            return false;
        }
    }

    private static bool VerifyRequestSignature(string authorization, string audience, string input, string signature, string holder)
    {
        if (input.Length > 512 || signature.Length > 128)
            return false;

        var match = SignatureInputPattern().Match(input);
        if (!match.Success)
            return false;

        var label = match.Groups["label"].Value;
        var parameters = match.Groups["parameters"].Value;
        var prefix = label + "=:";
        if (signature.Length <= prefix.Length || !signature.StartsWith(prefix, StringComparison.Ordinal) || !signature.EndsWith(':'))
            return false;

        var bytes = new byte[64];
        if (!Convert.TryFromBase64Chars(signature.AsSpan(prefix.Length, signature.Length - prefix.Length - 1),
                bytes, out var written) || written != bytes.Length)
            return false;

        var signingInput = $"\"authorization\": {authorization}\n\"atproto-space-audience\": {audience}\n\"@signature-params\": {parameters}";
        return VerifyP256(holder, Encoding.ASCII.GetBytes(signingInput), bytes);
    }

    private static bool VerifyP256(string key, byte[] input, byte[] signature)
    {
        try
        {
            return P256Keys.VerifySignature(key, input, signature);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or CryptographicException)
        {
            return false;
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HasDuplicateNames(JsonElement obj)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return obj.EnumerateObject().Any(property => !names.Add(property.Name));
    }

    // Initial supported profile is the canonical single-signature form emitted by the reference client.
    [GeneratedRegex("\\A(?<label>[a-z*][a-z0-9_.*-]*)=(?<parameters>\\(" + Components + "\\);tag=\"" + Tag + "\")\\z")]
    private static partial Regex SignatureInputPattern();

    private sealed record Token(string Issuer, string Subject, string Id, long Expires, string? Holder,
        string? Audience, string Algorithm, byte[] Input, byte[] Signature);
}

public sealed record SpaceCredential(SpaceReference Space, string HolderKey, string Id, long Expires);
