using System.Text.Json;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Configuration;

namespace BlueNilePds.Host.Services.OAuth;

/// <summary>A permission set as published, with its space permissions in Grants and its repo and rpc permissions in Others.</summary>
public sealed record SpacePermissionSetConsent(string Id, string? Title, string? Detail, IReadOnlyList<string> Grants, IReadOnlyList<string> Others);

/// <summary>What a scope comes to once its permission sets are read. Others holds everything that isn't about spaces.</summary>
public sealed record ResolvedSpacePermissions(string[] Grants, SpacePermissionSetConsent[] Sets, string[] Others);

public sealed class SpacePermissionResolver(ILexiconDocumentResolver lexicons, ServerEnvironment environment)
{
    private const int MaxSets = 16;
    /// <summary>For everything one request looks up. Whoever publishes a Lexicon decides how slowly it answers.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(15);

    public async Task<ResolvedSpacePermissions> ResolveAsync(string scope, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeLimit);
        var grants = new HashSet<string>(StringComparer.Ordinal);
        var others = new HashSet<string>(StringComparer.Ordinal);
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

            if (item is "atproto" or "transition:generic" or "transition:email" or "transition:chat.bsky")
            {
                others.Add(item);
                continue;
            }

            if (OAuthPermission.IsKnown(item))
            {
                if (OAuthPermission.Parse(item) is null)
                    throw new JsonException("Invalid permission.");
                others.Add(item);
                continue;
            }

            if (item != "include" && !item.StartsWith("include:", StringComparison.Ordinal) &&
                !item.StartsWith("include?", StringComparison.Ordinal))
                continue;

            if (sets.Count == MaxSets)
                throw new JsonException("Too many permission sets.");
            var (id, audience) = GetSetId(item);
            var document = await lexicons.ResolveAsync(id, limit.Token);
            var set = ReadSet(id, audience, document);
            if (!environment.PDS_SPACES_ENABLED && set.Grants.Count > 0)
                throw new JsonException("Spaces permissions are disabled.");
            sets.Add(set);
            grants.UnionWith(set.Grants);
            others.UnionWith(set.Others);
        }

        if (grants.Sum(grant => grant.Length + 1) > 8192)
            throw new JsonException("Expanded Spaces permissions exceed the token limit.");

        if (others.Sum(item => item.Length + 1) > 256 * 1024)
            throw new JsonException("Expanded permissions are too large.");

        return new ResolvedSpacePermissions(grants.ToArray(), sets.ToArray(), others.ToArray());
    }

    public async Task<SpaceTypeDeclaration> ResolveTypeAsync(string spaceType, CancellationToken cancellationToken) =>
        SpaceTypeDeclaration.Read(spaceType, await lexicons.ResolveAsync(spaceType, cancellationToken));

    private static (string Id, string? Audience) GetSetId(string scope)
    {
        var pieces = scope.Split('?', 2);
        string? id = pieces[0].StartsWith("include:", StringComparison.Ordinal) ? Uri.UnescapeDataString(pieces[0][8..]) : null;
        string? audience = null;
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
                    case "aud" when value.StartsWith("did:", StringComparison.Ordinal) && value.Contains('#'): audience = value; break;
                    default: throw new JsonException("Invalid include parameter.");
                }
            }
        }

        if (id is null || id == "*" || SpacePermission.Parse("space:" + id)?.SpaceType != id)
            throw new JsonException("An include requires a concrete permission-set NSID.");
        return (id, audience);
    }

    private static SpacePermissionSetConsent ReadSet(string id, string? audience, JsonElement item)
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
        var others = entries.EnumerateArray().Select(entry => ReadOther(entry, prefix, audience))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return new SpacePermissionSetConsent(id, Read(main, "title"), Read(main, "detail"), grants, others);
    }

    // Anything not fully understood is left out, because an unknown field may have narrowed the permission.
    private static string? ReadOther(JsonElement entry, string prefix, string? audience)
    {
        if (Read(entry, "type") != "permission" || Read(entry, "resource") is not ("repo" or "rpc"))
            return null;

        var resource = Read(entry, "resource")!;
        var main = resource == "repo" ? "collection" : "lxm";
        var inherits = false;
        var parameters = new List<string>();
        foreach (var property in entry.EnumerateObject())
        {
            if (property.Name is "type" or "resource")
                continue;

            if (property.Name == main || property.Name == "action" && resource == "repo")
            {
                if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() == 0)
                    return null;
                foreach (var value in property.Value.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.String || property.Name == main && !value.GetString()!.StartsWith(prefix, StringComparison.Ordinal))
                        return null;
                    parameters.Add(property.Name + "=" + Uri.EscapeDataString(value.GetString()!));
                }
            }
            else if (resource == "rpc" && property.Name == "aud" && property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() == "*")
            {
                parameters.Add("aud=*");
            }
            else if (resource == "rpc" && property.Name == "inheritAud" && property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                inherits = property.Value.GetBoolean();
            }
            else
            {
                return null;
            }
        }

        if (inherits)
        {
            if (audience is null || parameters.Contains("aud=*"))
                return null;
            parameters.Add("aud=" + Uri.EscapeDataString(audience));
        }

        var scope = resource + "?" + string.Join('&', parameters);
        return OAuthPermission.Parse(scope) is null ? null : scope;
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
