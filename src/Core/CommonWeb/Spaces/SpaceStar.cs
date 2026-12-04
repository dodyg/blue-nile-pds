using System.Runtime.CompilerServices;
using System.Text;
using BlueNilePds.Core.Common;
using PeterO.Cbor;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public static class SpaceStar
{
    public const string MediaType = "application/vnd.dasl.star";
    private static readonly byte[] Magic = [0x2a, 0x6c, 0x01, 0x00];
    private static readonly byte[] Pair = [1];
    private static readonly byte[] End = [0];
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static async Task WriteAsync(Stream output, CBORObject metadata,
        IAsyncEnumerable<(string Key, byte[] Content)> entries, CancellationToken ct)
    {
        await output.WriteAsync(Magic, ct);
        await WriteFrameAsync(output, CanonicalDagCbor.Encode(metadata), ct);
        await foreach (var (key, content) in entries.WithCancellation(ct))
        {
            await output.WriteAsync(Pair, ct);
            await WriteFrameAsync(output, Utf8.GetBytes(key), ct);
            await WriteFrameAsync(output, content, ct);
        }
        await output.WriteAsync(End, ct);
    }

    public static async Task<Reader> OpenAsync(Stream input, long limit, CancellationToken ct)
    {
        var reader = new Reader(input, limit);
        if (!(await reader.ReadExactAsync(Magic.Length, ct)).AsSpan().SequenceEqual(Magic))
            throw new InvalidDataException("Invalid STAR magic bytes.");
        reader.Metadata = ReadMap(await reader.ReadFrameAsync(64 * 1024, ct));
        return reader;
    }

    public static CBORObject ReadMap(byte[] content)
    {
        try
        {
            var value = CBORObject.DecodeFromBytes(content);
            if (value.Type != CBORType.Map || !CanonicalDagCbor.Encode(value).AsSpan().SequenceEqual(content))
                throw new InvalidDataException("Expected a canonical DAG-CBOR map.");
            return value;
        }
        catch (Exception e) when (e is CBORException or ArgumentException or DagCborEncodingException or InvalidOperationException or OverflowException or NotSupportedException)
        {
            throw new InvalidDataException("Invalid DAG-CBOR map.", e);
        }
    }

    public static string? String(CBORObject map, string key) =>
        map[key] is { Type: CBORType.TextString, IsTagged: false } value ? value.AsString() : null;

    public static byte[]? Bytes(CBORObject map, string key) =>
        map[key] is { Type: CBORType.ByteString, IsTagged: false } value ? value.GetByteString() : null;

    private static async Task WriteFrameAsync(Stream output, byte[] bytes, CancellationToken ct)
    {
        var length = (uint)bytes.Length;
        var prefix = new byte[5];
        var index = 0;
        while (length >= 128)
        {
            prefix[index++] = (byte)((length & 0x7f) | 0x80);
            length >>= 7;
        }
        prefix[index++] = (byte)length;
        await output.WriteAsync(prefix.AsMemory(0, index), ct);
        await output.WriteAsync(bytes, ct);
    }

    public sealed class Reader
    {
        private readonly Stream _input;
        private readonly byte[] _single = new byte[1];
        private long _remaining;

        internal Reader(Stream input, long maxLength)
        {
            _input = input;
            _remaining = maxLength;
        }

        public CBORObject Metadata { get; internal set; } = null!;

        public async IAsyncEnumerable<(string Key, byte[] Content)> ReadEntriesAsync([EnumeratorCancellation] CancellationToken ct)
        {
            while (true)
            {
                var control = await ReadOctetAsync(ct);
                if (control == 0)
                {
                    if (await _input.ReadAsync(_single, ct) != 0)
                        throw new InvalidDataException("Unexpected bytes after the STAR terminator.");
                    yield break;
                }
                if (control != 1)
                    throw new InvalidDataException("Invalid STAR entry marker.");

                string key;
                try
                {
                    key = Utf8.GetString(await ReadFrameAsync(4096, ct));
                }
                catch (DecoderFallbackException e)
                {
                    throw new InvalidDataException("Invalid STAR key encoding.", e);
                }
                yield return (key, await ReadFrameAsync(1024 * 1024, ct));
            }
        }

        internal async Task<byte[]> ReadFrameAsync(int max, CancellationToken ct)
        {
            ulong length = 0;
            for (var shift = 0; shift <= 56; shift += 7)
            {
                var octet = await ReadOctetAsync(ct);
                length |= (ulong)(octet & 127) << shift;
                if ((octet & 128) != 0)
                    continue;
                if ((shift != 0 && octet == 0) || length > (ulong)max)
                    throw new InvalidDataException("Invalid STAR frame length.");
                return await ReadExactAsync((int)length, ct);
            }
            throw new InvalidDataException("Invalid STAR frame length.");
        }

        internal async Task<byte[]> ReadExactAsync(int length, CancellationToken ct)
        {
            if (length > _remaining)
                throw new InvalidDataException("The STAR archive exceeds the configured limit.");
            var bytes = new byte[length];
            try
            {
                await _input.ReadExactlyAsync(bytes, ct);
            }
            catch (EndOfStreamException e)
            {
                throw new InvalidDataException("The STAR archive is truncated.", e);
            }
            _remaining -= length;
            return bytes;
        }

        private async Task<int> ReadOctetAsync(CancellationToken ct)
        {
            if (_remaining <= 0)
                throw new InvalidDataException("The STAR archive exceeds the configured limit.");
            if (await _input.ReadAsync(_single, ct) == 0)
                throw new InvalidDataException("The STAR archive is truncated.");
            _remaining--;
            return _single[0];
        }
    }
}
