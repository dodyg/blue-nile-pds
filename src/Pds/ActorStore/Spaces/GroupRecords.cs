using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

/// <summary>The Atmosphere Groups records this host reads or maintains (https://tangled.org/atmospheregroups.org/spec).</summary>
public static partial class GroupRecords
{
    public const string MetaSpace = "org.atgrp.meta";
    public const string MembersSpace = "org.atgrp.members";
    public const string Role = "org.atgrp.role";
    public const string Membership = "org.atgrp.membership";
    public const string Index = "org.atgrp.space";
    public const string Config = "org.atgrp.config";
    public const string InboxSpace = "org.atgrp.inbox";
    public const string Invite = "org.atgrp.invite";
    public const string Labeler = "org.atgrp.labeler";
    public const string Label = "com.atproto.label.record";

    public static bool IsRoleId(string value) => value.Length <= 512 && RoleId().IsMatch(value);

    // Record keys can't hold the escaped port of a did:web.
    public static string MemberKey(string did) => did.Replace("%3A", ":", StringComparison.Ordinal);

    /// <summary>Reads a number after the host as its port. It could also be a path, so what is looked up by DID goes through MemberDids.</summary>
    public static string MemberDid(string key) => EncodedPort().Replace(key, "$1%3A$2");

    /// <summary>Every DID that has this key.</summary>
    public static string[] MemberDids(string key) => new[] { MemberDid(key), key }.Distinct(StringComparer.Ordinal).ToArray();

    public static void Validate(string collection, string key, JsonElement value)
    {
        switch (collection)
        {
            case Role:
                if (!IsRoleId(key))
                    throw Error("InvalidRequest", "A role ID needs at least 3 characters, only lowercase letters and hyphens.");

                ReadOptionalStrings(value, "permissions", 2000);
                foreach (var role in ReadOptionalStrings(value, "canAssign", 512))
                {
                    if (role != "*" && !IsRoleId(role))
                        throw Error("InvalidRequest", "canAssign must hold role IDs or *.");
                }
                if (value.TryGetProperty("default", out var flag) && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Error("InvalidRequest", "Expected a boolean for default.");
                break;
            case Membership:
                if (!IsMemberKey(key))
                    throw Error("InvalidRequest", "A membership must be keyed by the member's DID.");
                if (!value.TryGetProperty("roles", out var roles) || ReadStrings(roles, "roles", 512).Any(role => !IsRoleId(role)))
                    throw Error("InvalidRequest", "A membership must list role IDs.");
                if (!value.TryGetProperty("createdAt", out var created) || created.ValueKind != JsonValueKind.String ||
                    !DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw Error("InvalidRequest", "A membership needs a createdAt date.");
                break;
            case Config:
                if (key != "self" || !value.TryGetProperty("joinPolicy", out var policy) || policy.ValueKind != JsonValueKind.String)
                    throw Error("InvalidRequest", "The group config needs a joinPolicy.");
                break;
        }
    }

    public static string[] ReadStrings(JsonElement value, string field, int maxLength)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 100 || value.EnumerateArray().Any(item =>
            item.ValueKind != JsonValueKind.String || item.GetString()!.Length is 0 || item.GetString()!.Length > maxLength))
            throw Error("InvalidRequest", $"Expected up to 100 strings for {field}.");
        return value.EnumerateArray().Select(item => item.GetString()!).ToArray();
    }

    /// <summary>Reads a stored list of role IDs. Records written before the space became a group's may hold anything.</summary>
    public static IEnumerable<string> StoredRoles(byte[] content, string field)
    {
        var value = DagCborJson.ToJsonElement(SpaceStar.ReadMap(content));
        if (!value.TryGetProperty(field, out var roles) || roles.ValueKind != JsonValueKind.Array)
            return [];
        return roles.EnumerateArray().Where(role => role.ValueKind == JsonValueKind.String).Select(role => role.GetString()!).ToArray();
    }

    private static string[] ReadOptionalStrings(JsonElement value, string field, int maxLength)
    {
        if (!value.TryGetProperty(field, out var items))
            return [];
        return ReadStrings(items, field, maxLength);
    }

    private static bool IsMemberKey(string key) => IsDid(MemberDid(key));

    [GeneratedRegex(@"\A[a-z-]{3,}\z")]
    private static partial Regex RoleId();

    [GeneratedRegex(@"\A(did:web:[^:]+):(\d{1,5})(?=:|\z)")]
    private static partial Regex EncodedPort();
}
