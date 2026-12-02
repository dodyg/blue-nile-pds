using System.Text;
using BlueNilePds.Core.Common;
using ComAtproto.Space;
using PeterO.Cbor;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public static class SpaceRepoStar
{
    public const string MediaType = "application/vnd.dasl.star";
    private static readonly byte[] Magic = [0x2a, 0x6c, 0x01, 0x00];
    private static readonly byte[] Pair = [1];
    private static readonly byte[] End = [0];

    public static async Task WriteAsync(Stream output, DefsCommit commit,
        IAsyncEnumerable<(string Collection, string Key, byte[] Content)> records, CancellationToken ct)
    {
        var metadata = CBORObject.NewMap();
        metadata.Add("$type", "atproto-space-repo");
        metadata.Add("space", commit.Space);
        metadata.Add("repo", commit.Repo.Value);
        metadata.Add("rev", commit.Rev);
        metadata.Add("ver", commit.Ver);
        metadata.Add("data", CBORObject.FromObject(commit.Data));

        await output.WriteAsync(Magic, ct);
        await WriteFrameAsync(output, CanonicalDagCbor.Encode(metadata), ct);
        await foreach (var (collection, key, content) in records.WithCancellation(ct))
        {
            await output.WriteAsync(Pair, ct);
            await WriteFrameAsync(output, Encoding.ASCII.GetBytes(collection + "/" + key), ct);
            await WriteFrameAsync(output, content, ct);
        }
        await output.WriteAsync(End, ct);
    }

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
}
