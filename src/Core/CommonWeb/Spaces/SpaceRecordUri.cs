using System.Diagnostics.CodeAnalysis;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public sealed record SpaceRecordUri
{
    private SpaceRecordUri(SpaceReference space, string author, string collection, string key)
    {
        Space = space;
        Author = author;
        Collection = collection;
        Key = key;
    }

    public SpaceReference Space { get; }
    public string Author { get; }
    public string Collection { get; }
    public string Key { get; }

    public static bool TryParse(string? value, [NotNullWhen(true)] out SpaceRecordUri? uri)
    {
        uri = null;
        if (value is null)
            return false;

        var parts = value.Split('/', 8);
        if (parts.Length != 7 ||
            !SpaceReference.TryParse(string.Join('/', parts, 0, 4), out var space) ||
            !SpaceReference.IsDid(parts[4]) || !SpaceReference.IsNsid(parts[5]) ||
            !SpaceReference.IsKey(parts[6]))
            return false;

        uri = new SpaceRecordUri(space, parts[4], parts[5], parts[6]);
        return true;
    }

    public override string ToString() => $"{Space}/{Author}/{Collection}/{Key}";
}
