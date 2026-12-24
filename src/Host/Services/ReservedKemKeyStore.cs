using System.Security.Cryptography;
using System.Text.Json;
using BlueNilePds.Core.Crypto;
using Microsoft.AspNetCore.DataProtection;

namespace BlueNilePds.Host.Services;

public sealed class ReservedKemKeyStore(IScratchCache cache, IDataProtectionProvider dataProtection)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    private readonly IDataProtector _protector = dataProtection.CreateProtector("atproto.space.kem.reservation.v1");

    public async Task<string> ReserveAsync(string? did)
    {
        using var key = SpaceKem.CreateKey();
        var publicKey = SpaceKem.GetPublicKey(key);
        var bytes = key.ExportPkcs8PrivateKey();
        try
        {
            var item = JsonSerializer.Serialize(new Reservation(did, _protector.Protect(bytes)));
            await cache.SetAsync(CacheKey(publicKey), item, Lifetime);
            return publicKey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async Task<ECDiffieHellman?> OpenAsync(string did, string publicKey)
    {
        var json = await cache.GetAsync(CacheKey(publicKey));
        if (json is null)
            return null;

        var reservation = JsonSerializer.Deserialize<Reservation>(json);
        if (reservation is null || (reservation.Did is not null && reservation.Did != did))
            return null;

        var pkcs8 = _protector.Unprotect(reservation.ProtectedKey);
        try
        {
            var key = SpaceKem.ImportKey(pkcs8);
            if (SpaceKem.GetPublicKey(key) == publicKey)
                return key;

            key.Dispose();
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    private static string CacheKey(string publicKey) => "reserved-kem-key:" + publicKey;

    private sealed record Reservation(string? Did, byte[] ProtectedKey);
}
