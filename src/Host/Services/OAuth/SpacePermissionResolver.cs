using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Configuration;

namespace BlueNilePds.Host.Services.OAuth;

public sealed record SpacePermissionSetConsent(string Id, string? Title, string? Detail, IReadOnlyList<string> Grants);
public sealed record ResolvedSpacePermissions(string[] Grants, SpacePermissionSetConsent[] Sets)
{
    public bool RequiresConsent => Grants.Length > 0 || Sets.Length > 0;
}

public sealed class SpacePermissionResolver(ILexiconDocumentResolver lexicons, ServerEnvironment environment)
{
    public async Task<ResolvedSpacePermissions> ResolveAsync(string scope, CancellationToken cancellationToken)
    {
        var grants = new HashSet<string>(StringComparer.Ordinal);
        var sets = new List<SpacePermissionSetConsent>();
        var scopes = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (scopes.Length > 128 || scope.Length > 8192)
            throw new JsonException("Too many OAuth scopes.");

        foreach (var item in scopes.Distinct(StringComparer.Ordinal))
        {
            if (SpacePermission.IsSpaceScope(item))
            {
                if (!environment.PDS_SPACES_ENABLED || SpacePermission.Parse(item) is null)
                    throw new JsonException("Invalid Spaces permission.");
                grants.Add(item);
                continue;
            }

            if (item != "include" && !item.StartsWith("include:", StringComparison.Ordinal) &&
                !item.StartsWith("include?", StringComparison.Ordinal))
                continue;

            var id = GetSetId(item);
            var document = await lexicons.ResolveAsync(id, cancellationToken);
            var set = ReadSet(id, document);
            if (!environment.PDS_SPACES_ENABLED && set.Grants.Count > 0)
                throw new JsonException("Spaces permissions are disabled.");
            sets.Add(set);
            grants.UnionWith(set.Grants);
        }

        if (grants.Sum(grant => grant.Length + 1) > 8192)
            throw new JsonException("Expanded Spaces permissions exceed the token limit.");

        return new ResolvedSpacePermissions(grants.ToArray(), sets.ToArray());
    }

    public async Task<SpaceTypeDeclaration> ResolveTypeAsync(string spaceType, CancellationToken cancellationToken) =>
        SpaceTypeDeclaration.Read(spaceType, await lexicons.ResolveAsync(spaceType, cancellationToken));

    private static string GetSetId(string scope)
    {
        var pieces = scope.Split('?', 2);
        string? id = pieces[0].StartsWith("include:", StringComparison.Ordinal) ? Uri.UnescapeDataString(pieces[0][8..]) : null;
        var parameters = new HashSet<string>(StringComparer.Ordinal);
        if (pieces.Length == 2 && pieces[1].Length > 0)
        {
            foreach (var field in pieces[1].Split('&'))
            {
                var pair = field.Split('=', 2);
                if (pair.Length != 2 || !parameters.Add(pair[0]) || pair[1].Length == 0)
                    throw new JsonException("Invalid include parameters.");
                var value = Uri.UnescapeDataString(pair[1]);
                switch (pair[0])
                {
                    case "nsid" when id is null && pieces[0] == "include": id = value; break;
                    case "aud" when value.StartsWith("did:", StringComparison.Ordinal) && value.Contains('#'): break;
                    default: throw new JsonException("Invalid include parameter.");
                }
            }
        }

        if (id is null || id == "*" || SpacePermission.Parse("space:" + id)?.SpaceType != id)
            throw new JsonException("An include requires a concrete permission-set NSID.");
        return id;
    }

    private static SpacePermissionSetConsent ReadSet(string id, JsonElement item)
    {
        if (Read(item, "id") != id || !item.TryGetProperty("lexicon", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
            !item.TryGetProperty("defs", out var definitions) || definitions.ValueKind != JsonValueKind.Object ||
            !definitions.TryGetProperty("main", out var main) || Read(main, "type") != "permission-set" ||
            !main.TryGetProperty("permissions", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new JsonException("Invalid permission-set Lexicon.");

        var prefix = id[..(id.LastIndexOf('.') + 1)];
        var grants = entries.EnumerateArray().Select(entry => ReadGrant(entry, prefix))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return new SpacePermissionSetConsent(id, Read(main, "title"), Read(main, "detail"), grants);
    }

    private static string? ReadGrant(JsonElement entry, string prefix)
    {
        if (Read(entry, "type") != "permission" || Read(entry, "resource") != "space" ||
            Read(entry, "spaceType") is not { } type || !type.StartsWith(prefix, StringComparison.Ordinal))
            return null;

        var fields = new HashSet<string>(StringComparer.Ordinal);
        var parameters = new List<string>();
        foreach (var property in entry.EnumerateObject())
        {
            if (!fields.Add(property.Name))
                return null;

            switch (property.Name)
            {
                case "type" or "resource" or "spaceType":
                    break;
                case "authority" or "skey" when property.Value.ValueKind == JsonValueKind.String:
                    parameters.Add(property.Name + "=" + Uri.EscapeDataString(property.Value.GetString()!));
                    break;
                case "collection" or "action" or "manage" when property.Value.ValueKind == JsonValueKind.Array:
                    if (property.Value.GetArrayLength() == 0)
                        return null;
                    foreach (var value in property.Value.EnumerateArray())
                    {
                        if (value.ValueKind != JsonValueKind.String)
                            return null;
                        parameters.Add(property.Name + "=" + Uri.EscapeDataString(value.GetString()!));
                    }
                    break;
                default:
                    return null;
            }
        }

        var scope = "space:" + type + (parameters.Count == 0 ? "" : "?" + string.Join('&', parameters));
        return SpacePermission.Parse(scope)?.SpaceType == type ? scope : null;
    }

    private static string? Read(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
