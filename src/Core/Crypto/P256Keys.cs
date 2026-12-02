extern alias SpaceCrypto;

using System.Security.Cryptography;
using SimpleBase;
using SpaceCrypto::Org.BouncyCastle.Asn1.Sec;

namespace BlueNilePds.Core.Crypto;

public static class P256Keys
{
    private const string DidPrefix = "did:key:z";

    public static ECParameters ReadPublicKey(string didKey)
    {
        if (!didKey.StartsWith(DidPrefix, StringComparison.Ordinal) || didKey.Length != 57)
            throw new ArgumentException("Expected a compressed P-256 did:key.");

        var bytes = Base58.Bitcoin.Decode(didKey[DidPrefix.Length..]);
        if (bytes.Length != 35 || bytes[0] != 0x80 || bytes[1] != 0x24 || bytes[2] is not (2 or 3))
            throw new ArgumentException("Expected a compressed P-256 multikey.");

        var point = SecNamedCurves.GetByName("secp256r1").Curve.DecodePoint(bytes[2..]).GetEncoded(false);
        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = point[1..33], Y = point[33..65] }
        };
    }

    public static string FormatPublicKey(ECPoint point) =>
        DidPrefix + Base58.Bitcoin.Encode([0x80, 0x24, (byte)(2 | (point.Y![^1] & 1)), ..point.X!]);

    public static bool VerifySignature(string didKey, ReadOnlySpan<byte> input, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64)
            return false;

        using var key = ECDsa.Create(ReadPublicKey(didKey));
        return key.VerifyData(input, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
