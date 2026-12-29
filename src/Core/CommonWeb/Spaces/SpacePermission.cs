namespace BlueNilePds.Core.CommonWeb.Spaces;

public enum SpaceAction { ReadSelf, Read, Create, Update, Delete }
public enum SpaceManagement { Create, Update, Delete }

public sealed class SpacePermission
{
    private static readonly SpaceAction[] DefaultActions = Enum.GetValues<SpaceAction>();
    private readonly HashSet<string>? _collections;
    private readonly HashSet<SpaceAction> _actions;
    private readonly HashSet<SpaceManagement> _management;

    private SpacePermission(string spaceType, string authority, string key, HashSet<string>? collections,
        HashSet<SpaceAction> actions, HashSet<SpaceManagement> management)
    {
        SpaceType = spaceType;
        Authority = authority;
        Key = key;
        _collections = collections;
        _actions = actions;
        _management = management;
    }

    public string SpaceType { get; }
    public string Authority { get; }
    public string Key { get; }

    public bool Has(SpaceAction action) => _actions.Contains(action);

    /// <summary>The collections named, or null when the space type's declaration names them.</summary>
    public IReadOnlyCollection<string>? Collections => _collections;
    public IReadOnlyCollection<SpaceManagement> Management => _management;

    public static string Format(string spaceType, string authority, string key, IEnumerable<string> collections, IEnumerable<SpaceAction> actions,
        IEnumerable<SpaceManagement> management)
    {
        var fields = new List<string>();
        if (authority != "self")
            fields.Add("authority=" + Uri.EscapeDataString(authority));
        if (key != "*")
            fields.Add("skey=" + Uri.EscapeDataString(key));
        fields.AddRange(collections.Order(StringComparer.Ordinal).Select(collection => "collection=" + Uri.EscapeDataString(collection)));
        fields.AddRange(actions.Order().Select(action => "action=" + action switch
        {
            SpaceAction.ReadSelf => "read_self", SpaceAction.Read => "read", SpaceAction.Create => "create", SpaceAction.Update => "update", _ => "delete"
        }));
        fields.AddRange(management.Order().Select(operation => "manage=" + operation.ToString().ToLowerInvariant()));
        var scope = "space:" + spaceType;
        if (fields.Count > 0)
            scope += "?" + string.Join('&', fields);
        return scope;
    }

    public static bool IsSpaceScope(string scope) =>
        scope == "space" || scope.StartsWith("space:", StringComparison.Ordinal) ||
        scope.StartsWith("space?", StringComparison.Ordinal);

    public static SpacePermission? Parse(string scope)
    {
        if (!IsSpaceScope(scope) || scope.Any(c => c is < '!' or > '~'))
            return null;

        var parts = scope.Split('?', 2);
        var type = parts[0].StartsWith("space:", StringComparison.Ordinal) ? Decode(parts[0][6..]) : null;
        string? authority = null;
        string? key = null;
        HashSet<string>? collections = null;
        var actions = new HashSet<SpaceAction>();
        var management = new HashSet<SpaceManagement>();

        if (parts.Length == 2 && parts[1].Length > 0)
        {
            foreach (var field in parts[1].Split('&'))
            {
                var pair = field.Split('=', 2);
                if (pair.Length != 2 || Decode(pair[1]) is not { Length: > 0 } value)
                    return null;

                switch (Decode(pair[0]))
                {
                    case "spaceType" when type is null && parts[0] == "space": type = value; break;
                    case "authority" when authority is null: authority = value; break;
                    case "skey" when key is null: key = value; break;
                    case "collection" when value == "*" || SpaceReference.IsNsid(value):
                        (collections ??= new(StringComparer.Ordinal)).Add(value);
                        break;
                    case "action" when ParseAction(value) is { } action && actions.Add(action): break;
                    case "manage" when ParseManagement(value) is { } operation && management.Add(operation): break;
                    default: return null;
                }
            }
        }

        if (type is null || (type != "*" && !SpaceReference.IsNsid(type)) ||
            (authority is not (null or "*" or "self") && !SpaceReference.IsDid(authority)) ||
            (key is not (null or "*") && !SpaceReference.IsKey(key)))
            return null;

        return new SpacePermission(type, authority ?? "self", key ?? "*", collections,
            actions.Count == 0 ? new(DefaultActions) : actions, management);
    }

    public bool AllowsAction(string accountDid, SpaceReference space, SpaceAction action, string? collection = null,
        SpaceTypeDeclaration? declaration = null)
    {
        if (!Matches(accountDid, space))
            return false;

        if (action == SpaceAction.ReadSelf)
            return _actions.Contains(SpaceAction.ReadSelf) || _actions.Contains(SpaceAction.Read);
        if (!_actions.Contains(action))
            return false;
        if (action == SpaceAction.Read)
            return true;

        return collection is not null && (_collections is not null
            ? _collections.Contains("*") || _collections.Contains(collection)
            : declaration?.Id == space.SpaceType && declaration.Collections.Contains(collection));
    }

    public bool UsesDeclaredCollections(string accountDid, SpaceReference space) =>
        _collections is null && Matches(accountDid, space);

    /// <summary>A permission for one key only allows a listing that leaves out what no permission allows reading.</summary>
    public bool AllowsListing(string accountDid, string? authority, string? spaceType, bool filtered = false) =>
        (Key == "*" || filtered) && (SpaceType == "*" || SpaceType == spaceType) &&
        (Authority == "*" || (Authority == "self" ? accountDid : Authority) == authority) &&
        (_actions.Contains(SpaceAction.ReadSelf) || _actions.Contains(SpaceAction.Read));

    public bool AllowsManagement(string accountDid, SpaceReference space, SpaceManagement operation) =>
        space.Authority == accountDid && Matches(accountDid, space) && _management.Contains(operation);

    public bool AllowsPlace(string accountDid, SpaceReference space) => Matches(accountDid, space);

    private bool Matches(string accountDid, SpaceReference space) =>
        (SpaceType == "*" || SpaceType == space.SpaceType) &&
        (Authority == "*" || (Authority == "self" ? accountDid : Authority) == space.Authority) &&
        (Key == "*" || Key == space.Key);

    private static SpaceAction? ParseAction(string value) => value switch
    {
        "read_self" => SpaceAction.ReadSelf, "read" => SpaceAction.Read, "create" => SpaceAction.Create,
        "update" => SpaceAction.Update, "delete" => SpaceAction.Delete, _ => null
    };

    private static SpaceManagement? ParseManagement(string value) => value switch
    {
        "create" => SpaceManagement.Create, "update" => SpaceManagement.Update, "delete" => SpaceManagement.Delete, _ => null
    };

    private static string? Decode(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%')
                continue;
            if (index + 2 >= value.Length || !char.IsAsciiHexDigit(value[index + 1]) || !char.IsAsciiHexDigit(value[index + 2]))
                return null;
            index += 2;
        }

        var decoded = Uri.UnescapeDataString(value);
        return decoded.Any(c => c is < '!' or > '~') ? null : decoded;
    }
}
