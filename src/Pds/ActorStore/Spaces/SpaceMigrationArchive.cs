using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Repo;
using ComAtproto.Space;
using PeterO.Cbor;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed record ArchivedRecord(SpaceRecordUri Uri, string Cid, JsonElement Value);
public sealed record SpaceRepoArchive(DefsCommit Commit, IReadOnlyList<ArchivedRecord> Records)
{
    public static async Task<SpaceRepoArchive> ReadAsync(SpaceStar.Reader archive, DefsCommit commit, CancellationToken ct)
    {
        var records = new List<ArchivedRecord>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var hash = new SpaceSetHash(null);
        await foreach (var (key, bytes) in archive.ReadEntriesAsync(ct))
        {
            if (!keys.Add(key) || !SpaceRecordUri.TryParse($"{commit.Space}/{commit.Repo.Value}/{key}", out var uri))
                throw new InvalidDataException("Invalid or duplicate STAR record path.");
            var map = SpaceStar.ReadMap(bytes);
            var value = DagCborJson.ToJsonElement(map);
            if (!CanonicalDagCbor.Encode(value).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException("The STAR record cannot be represented losslessly as atproto data.");
            var cid = Prepare.CidForBytes(bytes).ToString();
            hash.Apply(uri.Collection, uri.Key, cid, remove: false);
            records.Add(new(uri, cid, value));
        }

        if (!CryptographicOperations.FixedTimeEquals(hash.GetDigest(), commit.Data))
            throw new InvalidDataException("The STAR records do not match the repo commit digest.");

        return new(commit, records);
    }
}

public sealed record ArchivedWriter(string Did, string RepoRev, byte[] Digest, string SpaceRev);

public sealed partial record SpaceMetaArchive(SpaceReference Space, AuthorityPolicy Policy,
    IReadOnlyList<SpaceMemberChange> Members, IReadOnlyList<ArchivedWriter> Writers)
{
    private const string Profile = "atproto-space-meta";
    private const string MemberPrefix = SpaceWriterRepository.MemberCollection + "/";
    private const string WriterPrefix = "writer/";

    public Task WriteAsync(Stream output, CancellationToken ct)
    {
        var metadata = CBORObject.NewMap();
        metadata.Add("$type", Profile);
        metadata.Add("space", Space.ToString());
        metadata.Add("ver", 1);
        return SpaceStar.WriteAsync(output, metadata, EntriesAsync(ct), ct);
    }

    public static SpaceReference ReadReference(CBORObject metadata)
    {
        if (SpaceStar.String(metadata, "$type") != Profile || !Equals(metadata["ver"], CBORObject.FromObject(1)) ||
            !SpaceReference.TryParse(SpaceStar.String(metadata, "space"), out var reference))
            throw new InvalidDataException("Invalid STAR space metadata header.");
        return reference;
    }

    public static async Task<SpaceMetaArchive> ReadAsync(SpaceStar.Reader archive, SpaceReference reference, CancellationToken ct)
    {
        AuthorityPolicy? policy = null;
        var members = new List<SpaceMemberChange>();
        var writers = new List<ArchivedWriter>();
        var seenMembers = new HashSet<string>(StringComparer.Ordinal);
        var seenRevisions = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        await foreach (var (key, bytes) in archive.ReadEntriesAsync(ct))
        {
            var value = SpaceStar.ReadMap(bytes);
            if (policy is null)
            {
                if (key != "policy")
                    throw new InvalidDataException("The policy must be the first STAR entry.");
                policy = AuthorityPolicy.Parse(DagCborJson.ToJsonElement(value));
                continue;
            }

            if (previous is not null && string.CompareOrdinal(previous, key) >= 0)
                throw new InvalidDataException("Duplicate or out-of-order STAR metadata key.");
            previous = key;

            if (key.StartsWith(WriterPrefix, StringComparison.Ordinal))
            {
                var did = key[WriterPrefix.Length..];
                var repoRev = SpaceStar.String(value, "repoRev");
                var spaceRev = SpaceStar.String(value, "spaceRev");
                var digest = SpaceStar.Bytes(value, "data");
                if (!AuthorityPolicy.IsDid(did) || !SpaceRepoStar.IsRevision(repoRev) || !SpaceRepoStar.IsRevision(spaceRev) ||
                    digest is not { Length: 32 } || !seenRevisions.Add(spaceRev!))
                    throw new InvalidDataException("Invalid STAR writer entry.");
                writers.Add(new(did, repoRev!, digest, spaceRev!));
            }
            else if (policy.Type == AuthorityPolicy.Member && key.StartsWith(MemberPrefix, StringComparison.Ordinal))
            {
                var did = EncodedPort().Replace(key[MemberPrefix.Length..], "$1%3A$2");
                if (!AuthorityPolicy.IsDid(did) || !seenMembers.Add(did) || SpaceStar.String(value, "$type") is { } type &&
                    type != SpaceWriterRepository.MemberCollection)
                    throw new InvalidDataException("Invalid STAR membership entry.");
                members.Add(new(did, ReadFlag(value, "read"), ReadFlag(value, "write")));
            }
            else
            {
                throw new InvalidDataException("Unrecognized STAR policy state.");
            }
        }

        return new(reference, policy ?? throw new InvalidDataException("Missing STAR policy entry."), members, writers);
    }

    private async IAsyncEnumerable<(string Key, byte[] Content)> EntriesAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield return ("policy", CanonicalDagCbor.Encode(Policy.Value));
        foreach (var member in Members.OrderBy(item => MemberPath(item.Did), StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var value = CBORObject.NewMap();
            value.Add("$type", SpaceWriterRepository.MemberCollection);
            value.Add("read", member.Read == true);
            value.Add("write", member.Write == true);
            yield return (MemberPath(member.Did), CanonicalDagCbor.Encode(value));
        }
        foreach (var writer in Writers.OrderBy(item => item.Did, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var value = CBORObject.NewMap();
            value.Add("repoRev", writer.RepoRev);
            value.Add("data", CBORObject.FromObject(writer.Digest));
            value.Add("spaceRev", writer.SpaceRev);
            yield return (WriterPrefix + writer.Did, CanonicalDagCbor.Encode(value));
        }
    }

    private static string MemberPath(string did) => MemberPrefix + did.Replace("%3A", ":", StringComparison.Ordinal);

    private static bool ReadFlag(CBORObject value, string name) =>
        value[name] is { Type: CBORType.Boolean, IsTagged: false } flag ? flag.AsBoolean() :
            throw new InvalidDataException("Invalid STAR membership flag.");

    [GeneratedRegex(@"\A(did:web:[^:]+):(\d+)\z")]
    private static partial Regex EncodedPort();
}
