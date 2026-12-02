using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BlueNilePds.Core.CID;
using BlueNilePds.Core.Crypto;
using ComAtproto.Space;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public sealed record SpaceResponseMac(string CoveredHeader, string CoveredValue, string SignatureInput, string Signature);

public static partial class SpaceResponseMacFactory
{
    public static SpaceResponseMac CreateCommit(string acceptSignature, ECDiffieHellman author, DefsCommit commit)
    {
        if (commit.Ver != 1 || commit.Data.Length != 32 || !SpaceReference.IsDid(commit.Repo.Value) ||
            !SpaceReference.TryParse(commit.Space, out _) || !RevisionPattern().IsMatch(commit.Rev))
            throw new ArgumentException("Invalid space commit.", nameof(commit));

        var value = string.Create(CultureInfo.InvariantCulture,
            $"ver={commit.Ver}, repo=\"{commit.Repo.Value}\", space=\"{commit.Space}\", rev=\"{commit.Rev}\", data=:{Convert.ToBase64String(commit.Data)}:");
        return Create(acceptSignature, author, "atproto-space-commit", value);
    }

    public static SpaceResponseMac CreateRecord(string acceptSignature, ECDiffieHellman author, SpaceRecordUri uri, Cid cid) =>
        Create(acceptSignature, author, "atproto-space-record", $"uri=\"{uri}\", cid=\"{cid}\"");

    private static SpaceResponseMac Create(string header, ECDiffieHellman author, string profile, string value)
    {
        if (header.Length > 512)
            throw new ArgumentException("Invalid Spaces MAC request.", nameof(header));

        var match = RequestPattern().Match(header);
        if (!match.Success || match.Groups["field"].Value != profile || match.Groups["tag"].Value != profile)
            throw new ArgumentException("Invalid Spaces MAC request.", nameof(header));

        var label = match.Groups["label"].Value;
        var parameters = match.Groups["parameters"].Value;
        var secret = SpaceKem.Decapsulate(author, match.Groups["key"].Value);
        try
        {
            var input = $"\"{profile}\";sf: {value}\n\"@signature-params\": {parameters}";
            var signature = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(input));
            return new SpaceResponseMac(profile, value, $"{label}={parameters}",
                $"{label}=:{Convert.ToBase64String(signature)}:");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    // Canonical single-member form used by the reference SDK.
    [GeneratedRegex("\\A(?<label>[a-z*][a-z0-9_.*-]*)=(?<parameters>\\(\"(?<field>atproto-space-(?:commit|record))\";sf\\);keyid=\"(?<key>did:key:z[1-9A-HJ-NP-Za-km-z]+)\";tag=\"(?<tag>atproto-space-(?:commit|record))\")\\z")]
    private static partial Regex RequestPattern();

    [GeneratedRegex("\\A[2-7a-z]{13}\\z")]
    private static partial Regex RevisionPattern();
}
