using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueNilePds.Core.Crypto;

public static class SpaceKem
{
    public const string VerificationMethod = "atproto_kem";
    private static readonly byte[] KemSuite = [.. "KEM"u8, 0x00, 0x10];
    private static readonly byte[] HpkeSuite = [.. "HPKE"u8, 0x00, 0x10, 0x00, 0x01, 0xff, 0xff];

    public static ECDiffieHellman CreateKey() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public static ECDiffieHellman ImportKey(ReadOnlySpan<byte> pkcs8)
    {
        var key = CreateKey();
        try
        {
            key.ImportPkcs8PrivateKey(pkcs8, out var read);
            if (read != pkcs8.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new CryptographicException("Expected a P-256 KEM key.");

            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    public static string GetPublicKey(ECDiffieHellman key) => P256Keys.FormatPublicKey(key.ExportParameters(false).Q);

    public static byte[] Decapsulate(ECDiffieHellman author, string keyShare)
    {
        var peer = P256Keys.ReadPublicKey(keyShare);
        using var ephemeral = ECDiffieHellman.Create(peer);
        var own = author.ExportParameters(false).Q;
        var shared = author.DeriveRawSecretAgreement(ephemeral.PublicKey);
        try
        {
            return ExportSecret(shared, [4, ..peer.Q.X!, ..peer.Q.Y!, 4, ..own.X!, ..own.Y!]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private static byte[] ExportSecret(byte[] shared, byte[] kemContext)
    {
        var eaePrk = Extract(KemSuite, [], "eae_prk", shared);
        var kemSecret = Expand(KemSuite, eaePrk, "shared_secret", kemContext);
        var pskIdHash = Extract(HpkeSuite, [], "psk_id_hash", []);
        var infoHash = Extract(HpkeSuite, [], "info_hash", "atproto-mac"u8);
        var secret = Extract(HpkeSuite, kemSecret, "secret", []);
        var exporterSecret = Expand(HpkeSuite, secret, "exp", [0, ..pskIdHash, ..infoHash]);
        var output = Expand(HpkeSuite, exporterSecret, "sec", []);

        CryptographicOperations.ZeroMemory(eaePrk);
        CryptographicOperations.ZeroMemory(kemSecret);
        CryptographicOperations.ZeroMemory(secret);
        CryptographicOperations.ZeroMemory(exporterSecret);
        return output;
    }

    private static byte[] Extract(byte[] suite, byte[] salt, string label, ReadOnlySpan<byte> input)
    {
        byte[] labeledInput = [.. "HPKE-v1"u8, ..suite, ..Encoding.ASCII.GetBytes(label), ..input];
        try
        {
            return HKDF.Extract(HashAlgorithmName.SHA256, labeledInput, salt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(labeledInput);
        }
    }

    private static byte[] Expand(byte[] suite, byte[] key, string label, byte[] info) =>
        HKDF.Expand(HashAlgorithmName.SHA256, key, 32, [0, 32, .. "HPKE-v1"u8, ..suite, ..Encoding.ASCII.GetBytes(label), ..info]);
}
