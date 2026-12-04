using System.Runtime.CompilerServices;
using ComAtproto.Space;
using PeterO.Cbor;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public static class SpaceRepoStar
{
    private const string Profile = "atproto-space-repo";
    public const string MediaType = SpaceStar.MediaType;

    public static Task WriteAsync(Stream output, DefsCommit commit,
        IAsyncEnumerable<(string Collection, string Key, byte[] Content)> records, CancellationToken ct)
    {
        var metadata = CBORObject.NewMap();
        metadata.Add("$type", Profile);
        metadata.Add("space", commit.Space);
        metadata.Add("repo", commit.Repo.Value);
        metadata.Add("rev", commit.Rev);
        metadata.Add("ver", commit.Ver);
        metadata.Add("data", CBORObject.FromObject(commit.Data));
        return SpaceStar.WriteAsync(output, metadata, EntriesAsync(records, ct), ct);
    }

    public static DefsCommit ReadCommit(CBORObject metadata)
    {
        var space = SpaceStar.String(metadata, "space");
        var repo = SpaceStar.String(metadata, "repo");
        var rev = SpaceStar.String(metadata, "rev");
        var data = SpaceStar.Bytes(metadata, "data");
        if (SpaceStar.String(metadata, "$type") != Profile || !Equals(metadata["ver"], CBORObject.FromObject(1)) ||
            !SpaceReference.TryParse(space, out _) || repo is null || !SpaceReference.IsDid(repo) ||
            !IsRevision(rev) || data is not { Length: 32 })
            throw new InvalidDataException("Invalid STAR repo commit.");

        return new DefsCommit { Space = space!, Repo = repo, Rev = rev!, Data = data, Ver = 1 };
    }

    public static bool IsRevision(string? value) => value is { Length: 13 } &&
        value.All(c => c is >= '2' and <= '7' or >= 'a' and <= 'z');

    private static async IAsyncEnumerable<(string Key, byte[] Content)> EntriesAsync(
        IAsyncEnumerable<(string Collection, string Key, byte[] Content)> records, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var (collection, key, content) in records.WithCancellation(ct))
            yield return (collection + "/" + key, content);
    }
}
