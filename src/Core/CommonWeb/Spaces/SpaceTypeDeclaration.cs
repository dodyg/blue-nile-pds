using System.Collections.ObjectModel;
using System.Text.Json;

namespace BlueNilePds.Core.CommonWeb.Spaces;

public sealed record SpaceTypeDeclaration
{
    private SpaceTypeDeclaration(string id, string key, string? title, List<string> collections)
    {
        Id = id;
        Key = key;
        Title = title;
        Collections = collections.AsReadOnly();
    }

    public string Id { get; }
    public string Key { get; }
    public string? Title { get; }
    public ReadOnlyCollection<string> Collections { get; }

    /// <summary>Reads a resolved Lexicon document for the requested space type.</summary>
    public static SpaceTypeDeclaration Read(string expectedId, JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object ||
            !document.TryGetProperty("lexicon", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var lexiconVersion) || lexiconVersion != 1 ||
            !TryGetString(document, "id", out var id) || id != expectedId || !SpaceReference.IsNsid(expectedId) ||
            !document.TryGetProperty("defs", out var defs) || defs.ValueKind != JsonValueKind.Object ||
            !defs.TryGetProperty("main", out var main) || main.ValueKind != JsonValueKind.Object ||
            !TryGetString(main, "type", out var type) || type != "space" ||
            !TryGetString(main, "key", out var key) || string.IsNullOrEmpty(key) ||
            !main.TryGetProperty("collections", out var collections) || collections.ValueKind != JsonValueKind.Array)
            throw new JsonException("Invalid space type declaration.");

        var collectionNames = new List<string>();
        foreach (var collection in collections.EnumerateArray())
        {
            if (collection.ValueKind != JsonValueKind.String ||
                !SpaceReference.IsNsid(collection.GetString()!))
                throw new JsonException("Invalid collection in space type declaration.");

            collectionNames.Add(collection.GetString()!);
        }

        TryGetString(main, "title", out var title);
        return new SpaceTypeDeclaration(expectedId, key, title, collectionNames);
    }

    private static bool TryGetString(JsonElement value, string name, out string? result)
    {
        result = null;
        if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;

        result = property.GetString();
        return true;
    }
}
