using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace BlueNilePds.Host.Services.OAuth;

public sealed class DpopException(string error, string message) : Exception(message)
{
    public string Error { get; } = error;
}

/// <summary>Checks DPoP proofs (RFC 9449): each one signs one request, with a nonce from this server, and works once.</summary>
public sealed class DpopVerifier(TimeProvider clock)
{
    // A nonce works during its own step and the next, so for five minutes at most.
    private const int NonceSeconds = 150;
    private const int MaxAgeSeconds = 300;

    // New on every start, so a proof remembered only in memory can't be used again after a restart.
    private readonly byte[] _nonceKey = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, long> _used = new(StringComparer.Ordinal);
    private long _cleaned;

    private long Now => clock.GetUtcNow().ToUnixTimeSeconds();

    public string Nonce() => NonceAt(Now / NonceSeconds);

    /// <summary>Returns the thumbprint of the key that signed the proof.</summary>
    public string Verify(StringValues header, string method, string url, string accessToken) => Verify(header, method, url, accessToken, true);

    /// <summary>For the authorization server's own endpoints, where there is no access token yet.</summary>
    public string Verify(StringValues header, string method, string url) => Verify(header, method, url, null, true);

    /// <summary>For session tokens that were never bound to a key: checks the signature and the request only.</summary>
    public string VerifyUnbound(StringValues header, string method, string url) => Verify(header, method, url, null, false);

    private string Verify(StringValues header, string method, string url, string? accessToken, bool strict)
    {
        if (header.Count != 1 || header[0] is not { Length: > 0 and < 8192 } proof)
            throw Invalid("Expected one DPoP proof header.");

        try
        {
            var parts = proof.Split('.');
            if (parts.Length != 3)
                throw Invalid("The DPoP proof is not a JWT.");

            using var head = JsonDocument.Parse(Jose.Base64Url.Decode(parts[0]));
            using var body = JsonDocument.Parse(Jose.Base64Url.Decode(parts[1]));
            var key = CheckSignature(parts, head.RootElement);
            var claims = body.RootElement;
            if (Read(claims, "htm") != method || !IsSameTarget(Read(claims, "htu"), url))
                throw Invalid("The DPoP proof is for another request.");

            if (!claims.TryGetProperty("iat", out var iat) || iat.ValueKind != JsonValueKind.Number || !iat.TryGetInt64(out var issued) ||
                Math.Abs(Now - issued) > MaxAgeSeconds)
                throw Invalid("The DPoP proof is too old or from the future.");

            if (!strict)
                return key;

            if (accessToken is not null && Read(claims, "ath") != Hash(accessToken))
                throw Invalid("The DPoP proof is for another access token.");
            if (Read(claims, "jti") is not { Length: > 0 and <= 512 } id)
                throw Invalid("The DPoP proof has no ID.");
            if (!IsNonce(Read(claims, "nonce")))
                throw new DpopException("use_dpop_nonce", "The DPoP proof needs this server's current nonce.");
            if (!TryUse(key, id))
                throw Invalid("The DPoP proof was already used.");
            return key;
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException or CryptographicException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw Invalid("The DPoP proof can't be read.");
        }
    }

    private static string CheckSignature(string[] parts, JsonElement head)
    {
        if (Read(head, "typ") != "dpop+jwt" || Read(head, "alg") != "ES256" || head.TryGetProperty("crit", out _) ||
            !head.TryGetProperty("jwk", out var jwk) || jwk.ValueKind != JsonValueKind.Object || jwk.TryGetProperty("d", out _) ||
            Read(jwk, "kty") != "EC" || Read(jwk, "crv") != "P-256" || Read(jwk, "x") is not { } x || Read(jwk, "y") is not { } y)
            throw Invalid("Expected a DPoP proof signed with ES256 and carrying its public key.");

        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Jose.Base64Url.Decode(x), Y = Jose.Base64Url.Decode(y) }
        });
        if (!ecdsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Jose.Base64Url.Decode(parts[2]), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw Invalid("The DPoP proof's signature is wrong.");

        // RFC 7638: the required members in this order, with the key as this server read it.
        var point = ecdsa.ExportParameters(false).Q;
        return Hash($$"""{"crv":"P-256","kty":"EC","x":"{{Jose.Base64Url.Encode(point.X!)}}","y":"{{Jose.Base64Url.Encode(point.Y!)}}"}""");
    }

    private bool TryUse(string key, string id)
    {
        var now = Now;
        var step = now / NonceSeconds;
        if (Interlocked.Exchange(ref _cleaned, step) != step)
        {
            foreach (var (used, expires) in _used)
            {
                if (expires < now)
                    _used.TryRemove(used, out _);
            }
        }

        return _used.TryAdd(Hash(key + " " + id), now + 2 * NonceSeconds);
    }

    private bool IsNonce(string? nonce)
    {
        var step = Now / NonceSeconds;
        return nonce is not null && (nonce == NonceAt(step) || nonce == NonceAt(step - 1));
    }

    private string NonceAt(long step) => Jose.Base64Url.Encode(HMACSHA256.HashData(_nonceKey, BitConverter.GetBytes(step)));

    // RFC 9449 leaves the query and fragment out.
    private static bool IsSameTarget(string? claimed, string url) =>
        Uri.TryCreate(claimed, UriKind.Absolute, out var actual) && Uri.TryCreate(url, UriKind.Absolute, out var expected) &&
        actual.GetLeftPart(UriPartial.Path) == expected.GetLeftPart(UriPartial.Path);

    public static string Hash(string value) => Jose.Base64Url.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string? Read(JsonElement item, string name)
    {
        if (item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            return value.GetString();
        return null;
    }

    private static DpopException Invalid(string message) => new("invalid_dpop_proof", message);
}
