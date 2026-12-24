extern alias SpaceCrypto;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SpaceCrypto::Org.BouncyCastle.Crypto.Digests;

namespace BlueNilePds.Pds.ActorStore.Spaces;

internal sealed class SpaceSetHash
{
    private const int StateLength = 2048;
    private readonly byte[] _state;

    public SpaceSetHash(byte[]? state)
    {
        if (state is not null && state.Length != StateLength)
            throw new ArgumentException("Invalid space repo hash state length.", nameof(state));

        _state = state?.ToArray() ?? new byte[StateLength];
    }

    public byte[] GetState() => _state.ToArray();
    public byte[] GetDigest() => SHA256.HashData(_state);

    public void Apply(string collection, string rkey, string cid, bool remove)
    {
        var input = Encoding.UTF8.GetBytes($"{collection}/{rkey}/{cid}");
        Span<byte> expanded = stackalloc byte[StateLength];
        var blake3 = new Blake3Digest();
        blake3.BlockUpdate(input);
        blake3.OutputFinal(expanded);

        for (var offset = 0; offset < StateLength; offset += sizeof(ushort))
        {
            var before = BinaryPrimitives.ReadUInt16LittleEndian(_state.AsSpan(offset));
            var delta = BinaryPrimitives.ReadUInt16LittleEndian(expanded[offset..]);
            var after = unchecked((ushort)(remove ? before - delta : before + delta));
            BinaryPrimitives.WriteUInt16LittleEndian(_state.AsSpan(offset), after);
        }
    }
}
