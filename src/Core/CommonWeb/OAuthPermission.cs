using BlueNilePds.Core.CommonWeb.Spaces;

namespace BlueNilePds.Core.CommonWeb;

/// <summary>One repo, rpc, blob, account or identity permission (https://atproto.com/specs/permission). Spaces have <see cref="SpacePermission"/>.</summary>
public sealed class OAuthPermission
{
    private static readonly Dictionary<string, string> Positional = new(StringComparer.Ordinal)
    {
        ["repo"] = "collection", ["rpc"] = "lxm", ["blob"] = "accept", ["account"] = "attr", ["identity"] = "attr"
    };

    private static readonly string[] RepoActions = ["create", "update", "delete"];
    private readonly Dictionary<string, List<string>> _values;

    private OAuthPermission(string resource, Dictionary<string, List<string>> values)
    {
        Resource = resource;
        _values = values;
    }

    public string Resource { get; }
    public IReadOnlyList<string> this[string name] => _values.GetValueOrDefault(name) ?? [];

    public static bool IsKnown(string scope) => Positional.ContainsKey(scope.Split(':', '?')[0]);

    public static OAuthPermission? Parse(string scope)
    {
        if (scope.Any(c => c is < '!' or > '~'))
            return null;

        var parts = scope.Split('?', 2);
        var head = parts[0].Split(':', 2);
        if (!Positional.TryGetValue(head[0], out var positional))
            return null;

        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (head.Length == 2)
        {
            if (Decode(head[1]) is not { Length: > 0 } value)
                return null;
            values[positional] = [value];
        }

        if (parts.Length == 2 && parts[1].Length > 0)
        {
            foreach (var field in parts[1].Split('&'))
            {
                var pair = field.Split('=', 2);
                if (pair.Length != 2 || Decode(pair[0]) is not { Length: > 0 } name || Decode(pair[1]) is not { Length: > 0 } value ||
                    name == positional && head.Length == 2)
                    return null;
                if (!values.TryGetValue(name, out var list))
                    values[name] = list = [];
                if (list.Contains(value))
                    return null;
                list.Add(value);
            }
        }

        var permission = new OAuthPermission(head[0], values);
        return permission.IsValid() ? permission : null;
    }

    private bool IsValid() => Resource switch
    {
        "repo" => Only("collection", "action") && this["collection"].Count > 0 && this["collection"].All(IsMethodOrAll) &&
            this["action"].All(RepoActions.Contains),
        "rpc" => Only("lxm", "aud") && this["lxm"].Count > 0 && this["lxm"].All(IsMethodOrAll) && this["aud"].Count == 1 && IsAudience(this["aud"][0]) &&
            !(this["aud"][0] == "*" && this["lxm"].Contains("*")),
        "blob" => Only("accept") && this["accept"].Count > 0 && this["accept"].All(IsMimePattern),
        "account" => Only("attr", "action") && this["attr"].Count == 1 && this["attr"][0] is "email" or "repo" &&
            this["action"].Count <= 1 && this["action"].All(action => action is "read" or "manage"),
        "identity" => Only("attr") && this["attr"].Count == 1 && this["attr"][0] is "handle" or "*",
        _ => false
    };

    private bool Only(params string[] names) => _values.Keys.All(names.Contains);

    public bool AllowsRepo(string collection, string action) =>
        Resource == "repo" && (this["collection"].Contains("*") || this["collection"].Contains(collection)) &&
        (this["action"].Count == 0 || this["action"].Contains(action));

    public bool AllowsRpc(string method, string audience) =>
        Resource == "rpc" && (this["lxm"].Contains("*") || this["lxm"].Contains(method)) && (this["aud"][0] == "*" || this["aud"][0] == audience);

    /// <summary>Whether this permission allows files of every type the pattern stands for.</summary>
    public bool CoversBlob(string pattern) => Resource == "blob" && this["accept"].Any(held => held == "*/*" || string.Equals(held, pattern, StringComparison.OrdinalIgnoreCase) ||
        held.EndsWith("/*", StringComparison.Ordinal) && pattern.StartsWith(held[..^1], StringComparison.OrdinalIgnoreCase));

    public bool AllowsBlob(string mimeType) => Resource == "blob" && this["accept"].Any(pattern => Accepts(pattern, mimeType));

    public bool AllowsAccount(string attribute, bool manage) =>
        Resource == "account" && this["attr"][0] == attribute && (!manage || this["action"].Contains("manage"));

    public bool AllowsIdentity(string attribute) => Resource == "identity" && (this["attr"][0] == "*" || this["attr"][0] == attribute);

    private static bool Accepts(string pattern, string mimeType)
    {
        var type = mimeType.Split(';', 2)[0].Trim();
        if (type.Contains('*') || !IsMimePattern(type))
            return false;
        return pattern == "*/*" || pattern.EndsWith("/*", StringComparison.Ordinal)
            ? pattern == "*/*" || type.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(pattern, type, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMimePattern(string value) =>
        value.Split('/') is [{ Length: > 0 } type, { Length: > 0 } subtype] && (type != "*" || subtype == "*") &&
        !type[..^1].Contains('*') && (type == "*" || !type.Contains('*')) && (subtype == "*" || !subtype.Contains('*'));

    private static bool IsMethodOrAll(string value) => value == "*" || SpaceReference.IsNsid(value);

    private static bool IsAudience(string value) =>
        value == "*" || value.Split('#') is [var did, { Length: > 0 }] && SpaceReference.IsDid(did);

    private static string? Decode(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '%' && (index + 2 >= value.Length || !char.IsAsciiHexDigit(value[index + 1]) || !char.IsAsciiHexDigit(value[index + 2])))
                return null;
        }

        var decoded = Uri.UnescapeDataString(value);
        return decoded.Any(c => c is < '!' or > '~') ? null : decoded;
    }
}

/// <summary>What an OAuth session may do outside spaces: its own scopes, and those of the permission sets it includes.</summary>
public sealed class OAuthPermissions
{
    private readonly HashSet<string> _scopes;
    private readonly OAuthPermission[] _permissions;

    public OAuthPermissions(IEnumerable<string> scopes)
    {
        _scopes = scopes.ToHashSet(StringComparer.Ordinal);
        _permissions = _scopes.Select(OAuthPermission.Parse).OfType<OAuthPermission>().ToArray();
    }

    // The scopes from before permissions existed: what an app password may do.
    private bool Generic => _scopes.Contains("transition:generic");

    public bool AllowsRepo(string collection, string action) => Generic || _permissions.Any(item => item.AllowsRepo(collection, action));

    public bool AllowsBlob(string mimeType) => Generic || _permissions.Any(item => item.AllowsBlob(mimeType));

    /// <summary>A method of "*" asks for a token that is good for every method of the service.</summary>
    public bool AllowsRpc(string method, string audience)
    {
        if (_permissions.Any(item => item.AllowsRpc(method, audience)))
            return true;
        if (!Generic || method == "*")
            return false;
        return !method.StartsWith("chat.bsky.", StringComparison.Ordinal) || _scopes.Contains("transition:chat.bsky");
    }

    public bool AllowsAccount(string attribute, bool manage) =>
        _permissions.Any(item => item.AllowsAccount(attribute, manage)) || attribute == "email" && !manage && _scopes.Contains("transition:email");

    public bool AllowsIdentity(string attribute) => _permissions.Any(item => item.AllowsIdentity(attribute));
}
