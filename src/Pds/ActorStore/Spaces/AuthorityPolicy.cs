using System.Text.Json;
using CarpaNet;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed record AuthorityPolicy(string Type, JsonElement Value, bool PublishPolicy, bool PublishMembers,
    bool PublicRead, bool PublicWrite, string[]? AllowedApps, string? ManagingApp)
{
    public const string Personal = "com.atproto.personalspace.policy";
    public const string Member = "com.atproto.memberspace.policy";
    public const string Managed = "com.atproto.managedspace.policy";

    public static AuthorityPolicy Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("$type", out var discriminator) ||
            discriminator.ValueKind != JsonValueKind.String)
            throw Error("InvalidRequest", "Expected a typed space policy.");

        var type = discriminator.GetString()!;
        var policy = new Dictionary<string, object?> { ["$type"] = type };
        var publishPolicy = false;
        var publishMembers = false;
        var publicRead = false;
        var publicWrite = false;
        string[]? allowedApps = null;
        string? managingApp = null;
        switch (type)
        {
            case Personal:
                break;
            case Member:
                policy["publicRead"] = publicRead = ReadFlag(value, "publicRead");
                policy["publicWrite"] = publicWrite = ReadFlag(value, "publicWrite");
                policy["publishPolicy"] = publishPolicy = ReadFlag(value, "publishPolicy");
                policy["publishMembers"] = publishMembers = ReadFlag(value, "publishMembers");
                if (value.TryGetProperty("allowedApps", out var apps))
                {
                    if (apps.ValueKind != JsonValueKind.Array || apps.EnumerateArray().Any(app =>
                        app.ValueKind != JsonValueKind.String || !Uri.TryCreate(app.GetString(), UriKind.Absolute, out _)))
                        throw Error("InvalidRequest", "Invalid allowedApps.");

                    policy["allowedApps"] = allowedApps = apps.EnumerateArray().Select(app => app.GetString()!).ToArray();
                }
                break;
            case Managed:
                if (!value.TryGetProperty("managingApp", out var app) || app.ValueKind != JsonValueKind.String ||
                    !TryParseService(app.GetString()!, out _, out _))
                    throw Error("InvalidRequest", "Expected a DID service reference for managingApp.");

                policy["managingApp"] = managingApp = app.GetString();
                policy["publishPolicy"] = publishPolicy = ReadFlag(value, "publishPolicy");
                break;
            default:
                throw Error("UnsupportedPolicy", "Unsupported space policy.");
        }
        return new AuthorityPolicy(type, JsonSerializer.SerializeToElement(policy), publishPolicy, publishMembers,
            publicRead, publicWrite, allowedApps, managingApp);
    }

    public static bool TryParseService(string value, out string did, out string service)
    {
        var parts = value.Split('#', 3);
        did = parts[0];
        service = parts.Length == 2 ? parts[1] : "";
        return IsDid(did) && service.Length is > 0 and <= 128 &&
            service.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    }

    public static bool IsDid(string value) => value.Length > 0 && !value.EndsWith('\n') && ATDid.IsValid(value);

    private static bool ReadFlag(JsonElement value, string field)
    {
        if (!value.TryGetProperty(field, out var flag))
            return false;

        if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Error("InvalidRequest", $"Expected a boolean for {field}.");
        return flag.GetBoolean();
    }

    public static XRPCError Error(string name, string detail) => new(new InvalidRequestErrorDetail(name, detail));
}
