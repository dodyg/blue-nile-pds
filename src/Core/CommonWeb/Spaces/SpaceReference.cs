using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using BlueNilePds.Core.Common;
using CarpaNet;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public sealed partial record SpaceReference
{
    internal const string Prefix = "at:space/";

    private SpaceReference(string authority, string spaceType, string key)
    {
        Authority = authority;
        SpaceType = spaceType;
        Key = key;
    }

    public string Authority { get; }
    public string SpaceType { get; }
    public string Key { get; }

    public static bool TryParse(string? value, [NotNullWhen(true)] out SpaceReference? reference)
    {
        reference = null;
        if (value is null || !value.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        var parts = value[Prefix.Length..].Split('/', 4);
        if (parts.Length != 3 || !IsDid(parts[0]) || !IsNsid(parts[1]) || !IsKey(parts[2]))
            return false;

        reference = new SpaceReference(parts[0], parts[1], parts[2]);
        return true;
    }

    public override string ToString() => $"{Prefix}{Authority}/{SpaceType}/{Key}";

    internal static bool IsDid(string value) =>
        value.Length > 0 && !value.EndsWith('\n') && ATDid.IsValid(value);

    internal static bool IsNsid(string value) =>
        value.Length <= 317 && NsidPattern().IsMatch(value);

    internal static bool IsKey(string value) =>
        !value.EndsWith('\n') && RecordKey.IsValidRecordKey(value);

    [GeneratedRegex(@"\A[A-Za-z](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+\.[A-Za-z][A-Za-z0-9]{0,62}\z")]
    private static partial Regex NsidPattern();
}
