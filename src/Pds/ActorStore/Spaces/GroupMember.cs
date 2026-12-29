using System.Text.Json;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Common;
using BlueNilePds.Pds.Xrpc;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

/// <summary>
/// What a member may do as the group, from the roles they hold at this moment (https://tangled.org/atmospheregroups.org/spec, Roles and Access).
/// A role's own permissions count everywhere, and those in a space's policy count in that space.
/// </summary>
public sealed class GroupMember
{
    public static readonly string[] Methods =
    [
        "org.atgrp.listJoinRequests", "org.atgrp.denyJoinRequest", "org.atgrp.mod.querySubjects", "org.atgrp.mod.querySubjectHistory", "org.atgrp.mod.updateSubject"
    ];

    private static readonly SpaceAction[] Writes = [SpaceAction.Create, SpaceAction.Update, SpaceAction.Delete];
    private static readonly Dictionary<string, string[]> Sets = ReadSets();

    private readonly HashSet<string> _roles;
    private readonly HashSet<string> _assignable;
    private readonly OAuthPermission[] _permissions;
    private readonly SpacePermission[] _spaces;
    private readonly Dictionary<string, AuthorityPolicy> _policies;

    internal GroupMember(string group, string did, IEnumerable<string> roles, IEnumerable<string> assignable, IEnumerable<string> permissions,
        Dictionary<string, AuthorityPolicy> policies)
    {
        Group = group;
        Did = did;
        _roles = roles.ToHashSet(StringComparer.Ordinal);
        _assignable = assignable.ToHashSet(StringComparer.Ordinal);
        var held = permissions.SelectMany(Expand).ToArray();
        _permissions = held.Select(OAuthPermission.Parse).OfType<OAuthPermission>().ToArray();
        _spaces = held.Select(SpacePermission.Parse).OfType<SpacePermission>().ToArray();
        _policies = policies;
        MayDoAnything = Writes.All(action => MayWriteRepo("*", action.ToString().ToLowerInvariant()));
    }

    public string Group { get; }
    public string Did { get; }

    /// <summary>Holds all public records. Whoever does may also act as the group in other places, where this host can't see what is done.</summary>
    public bool MayDoAnything { get; }

    public bool MayAssign(string role) => _assignable.Contains("*") || _assignable.Contains(role);

    public bool MayWriteRepo(string collection, string action) => _permissions.Any(item => item.AllowsRepo(collection, action));

    public bool MayUpload(string mimeType) => _permissions.Any(item => item.AllowsBlob(mimeType));

    public bool MayCall(string method, string audience)
    {
        if (Methods.Contains(method))
            return _permissions.Any(item => item.AllowsRpc(method, audience));
        return MayDoAnything;
    }

    public bool MayRead(SpaceReference space)
    {
        if (space.Authority != Group)
            return MayDoAnything;
        if (!_policies.TryGetValue(space.ToString(), out var policy))
            return false;
        if (policy.Type != AuthorityPolicy.Group)
            return MayDoAnything;
        return policy.PublicRead || policy.Grants.Any(grant => grant.Read && _roles.Contains(grant.Role));
    }

    /// <summary>Whether they may read what the group itself wrote in a space, such as its invites in people's inboxes. In its own spaces that takes the space's read access.</summary>
    public bool MayReadOwn(SpaceReference space) =>
        MayRead(space) || space.Authority != Group && HeldIn(space).Any(item => item.AllowsAction(Group, space, SpaceAction.ReadSelf));

    public bool MayWrite(SpaceReference space, SpaceAction action, string collection) =>
        space.Authority != Group && MayDoAnything || HeldIn(space).Any(item => item.AllowsAction(Group, space, action, collection));

    public bool MayManage(SpaceReference space, SpaceManagement operation) =>
        HeldIn(space).Any(item => item.AllowsManagement(Group, space, operation));

    /// <summary>Changing a member takes the right to assign every role that is given or taken. Putting one out takes it for all their roles.</summary>
    internal void CheckMembership(IEnumerable<string> before, IEnumerable<string> after)
    {
        var changed = before.ToHashSet(StringComparer.Ordinal);
        changed.SymmetricExceptWith(after);
        if (changed.FirstOrDefault(role => !MayAssign(role)) is { } refused)
            throw Refuse("NotAssignable", $"Your roles can't give or take the role {refused}.");
    }

    /// <summary>Nobody gives a role more than they hold themselves.</summary>
    internal void CheckRole(string role, JsonElement? before, JsonElement? after)
    {
        if (!MayAssign(role))
            throw Refuse("NotAssignable", $"Your roles can't change the role {role}.");

        foreach (var added in Strings(after, "canAssign").Except(Strings(before, "canAssign")))
        {
            if (added == "*" && !_assignable.Contains("*") || !MayAssign(added))
                throw Refuse("NotAssignable", $"Your roles can't let others give the role {added}.");
        }
        CheckAdded(Strings(before, "permissions"), Strings(after, "permissions"), _spaces);
    }

    internal void CheckPolicy(SpaceReference space, AuthorityPolicy? before, AuthorityPolicy after)
    {
        if (after.Type != AuthorityPolicy.Group || before is not null && before.Type != AuthorityPolicy.Group)
            throw Refuse("Forbidden", "Only the group itself can use another kind of policy.");
        if (after.PublicRead && before is { PublicRead: false } && !MayRead(space))
            throw Refuse("ScopeNotHeld", "Your roles can't read this space, so you can't open it to everyone.");

        var none = new GroupGrant("", false, false, []);
        foreach (var role in after.Grants.Concat(before?.Grants ?? []).Select(grant => grant.Role).Distinct(StringComparer.Ordinal))
        {
            var old = before?.Grants.FirstOrDefault(grant => grant.Role == role) ?? none;
            var next = after.Grants.FirstOrDefault(grant => grant.Role == role) ?? none;
            if (old.Read == next.Read && old.Write == next.Write && old.Permissions.ToHashSet().SetEquals(next.Permissions))
                continue;

            // Whoever makes a space decides who enters it. Only what others may do as the group is limited there.
            CheckAdded(old.Permissions, next.Permissions, HeldIn(space));
            if (before is null)
                continue;

            if (!MayAssign(role))
                throw Refuse("NotAssignable", $"Your roles can't change what the role {role} may do here.");
            if (next.Read && !old.Read && !MayRead(space) ||
                next.Write && !old.Write && !before.Grants.Any(grant => grant.Write && _roles.Contains(grant.Role)))
                throw Refuse("ScopeNotHeld", "Your roles don't have the access you are giving.");
        }
    }

    /// <summary>Keeps the parts of a request that the member's roles allow. What they come to hold later isn't the app's.</summary>
    public string[] Narrow(IEnumerable<string> scopes, IReadOnlyDictionary<string, SpaceTypeDeclaration> declarations)
    {
        var kept = new List<string>();
        foreach (var scope in scopes)
        {
            if (scope == "atproto" || scope is "transition:generic" or "transition:chat.bsky" && MayDoAnything)
                kept.Add(scope);
            else if (OAuthPermission.Parse(scope) is { } permission)
                kept.AddRange(Narrow(permission, scope));
            else if (SpacePermission.Parse(scope) is { } space)
                kept.AddRange(Narrow(space, scope, declarations));
        }
        return kept.Distinct(StringComparer.Ordinal).ToArray();
    }

    private IEnumerable<string> Narrow(OAuthPermission wanted, string scope)
    {
        switch (wanted.Resource)
        {
            case "repo":
                foreach (var held in _permissions.Where(item => item.Resource == "repo"))
                {
                    var collections = Common(wanted["collection"], held["collection"]);
                    var actions = Common(OrAll(wanted["action"]), OrAll(held["action"]));
                    if (collections.Length > 0 && actions.Length > 0)
                        yield return "repo?" + Fields("collection", collections) + "&" + Fields("action", actions);
                }
                break;
            case "blob":
                foreach (var held in _permissions.Where(item => item.Resource == "blob"))
                {
                    var accept = wanted["accept"].Where(held.CoversBlob).Concat(held["accept"].Where(wanted.CoversBlob)).Distinct(StringComparer.Ordinal).ToArray();
                    if (accept.Length > 0)
                        yield return "blob?" + Fields("accept", accept);
                }
                break;
            case "rpc":
                var audience = wanted["aud"][0];
                var methods = wanted["lxm"].Where(method => MayCall(method, audience)).ToArray();
                if (methods.Length == wanted["lxm"].Count)
                    yield return scope;
                else if (methods.Length > 0)
                    yield return "rpc?" + Fields("lxm", methods) + "&" + Fields("aud", [audience]);
                break;
        }
    }

    private IEnumerable<string> Narrow(SpacePermission wanted, string scope, IReadOnlyDictionary<string, SpaceTypeDeclaration> declarations)
    {
        var authority = wanted.Authority;
        if (authority == "self")
            authority = Group;
        if (authority != Group && MayDoAnything)
        {
            yield return scope;
            yield break;
        }

        IReadOnlyCollection<string> collections = wanted.Collections ?? [];
        if (wanted.Collections is null && declarations.TryGetValue(wanted.SpaceType, out var declaration))
            collections = declaration.Collections;

        var policies = _policies.Where(item => item.Value.Type == AuthorityPolicy.Group && SpaceReference.TryParse(item.Key, out _))
            .Select(item => (Space: ParseSpace(item.Key), item.Value.Grants)).ToArray();
        var reads = new[] { SpaceAction.ReadSelf, SpaceAction.Read }.Where(wanted.Has).ToArray();
        if (reads.Length > 0 && (authority == "*" || authority == Group) && policies.Any(item => Fits(item.Space) && MayRead(item.Space)))
            yield return SpacePermission.Format(wanted.SpaceType, Group, wanted.Key, [], reads, []);

        foreach (var held in _spaces)
        {
            if (Meet(held, held.SpaceType, held.Authority, held.Key) is { } part)
                yield return part;
        }

        foreach (var (space, grants) in policies)
        {
            foreach (var held in grants.Where(grant => _roles.Contains(grant.Role)).SelectMany(grant => grant.Permissions).SelectMany(Expand)
                .Select(SpacePermission.Parse).OfType<SpacePermission>().Where(item => item.AllowsPlace(Group, space)))
            {
                if (Meet(held, space.SpaceType, space.Authority, space.Key) is { } part)
                    yield return part;
            }
        }

        bool Fits(SpaceReference space) => (wanted.SpaceType == "*" || wanted.SpaceType == space.SpaceType) && (wanted.Key == "*" || wanted.Key == space.Key);

        string? Meet(SpacePermission held, string type, string owner, string key)
        {
            if (owner == "self")
                owner = Group;
            if (Overlap(wanted.SpaceType, type) is not { } sharedType || Overlap(authority, owner) is not { } sharedOwner || Overlap(wanted.Key, key) is not { } sharedKey)
                return null;

            var shared = Common(collections, held.Collections ?? []);
            var actions = Writes.Where(action => shared.Length > 0 && wanted.Has(action) && held.Has(action)).ToList();
            var management = wanted.Management.Intersect(held.Management).ToArray();
            // The group's own spaces are read by their policies.
            var readsOwn = sharedOwner != Group && ReadsOwn(wanted) && ReadsOwn(held);
            if (actions.Count == 0 && management.Length == 0 && !readsOwn)
                return null;
            if (actions.Count == 0)
                shared = [];
            if (actions.Count == 0 || readsOwn)
                actions.Add(SpaceAction.ReadSelf);
            return SpacePermission.Format(sharedType, sharedOwner, sharedKey, shared, actions, management);
        }
    }

    private void CheckAdded(IEnumerable<string> before, IEnumerable<string> after, IReadOnlyCollection<SpacePermission> spaces)
    {
        foreach (var added in after.Except(before, StringComparer.Ordinal))
        {
            var parts = Expand(added).ToArray();
            if (parts.Length == 0 || !parts.All(part => Covers(part, spaces)))
                throw Refuse("ScopeNotHeld", $"Your roles don't hold {added}, so you can't give it.");
        }
    }

    private bool Covers(string scope, IReadOnlyCollection<SpacePermission> spaces)
    {
        if (SpacePermission.Parse(scope) is { } space)
        {
            var places = spaces.Where(held => (held.SpaceType == "*" || held.SpaceType == space.SpaceType) &&
                (held.Authority == "*" || Owner(held.Authority) == Owner(space.Authority)) && (held.Key == "*" || held.Key == space.Key)).ToArray();
            if (Owner(space.Authority) != Group && ReadsOwn(space) && !MayDoAnything && !places.Any(ReadsOwn))
                return false;
            return space.Management.All(operation => places.Any(held => held.Management.Contains(operation))) &&
                (space.Collections ?? ["*"]).All(collection => Writes.Where(space.Has).All(action =>
                    places.Any(held => held.Has(action) && held.Collections is { } own && (own.Contains("*") || own.Contains(collection)))));
        }

        if (OAuthPermission.Parse(scope) is not { } wanted)
            return false;
        return wanted.Resource switch
        {
            "repo" => wanted["collection"].All(collection => OrAll(wanted["action"]).All(action => MayWriteRepo(collection, action))),
            "blob" => wanted["accept"].All(pattern => _permissions.Any(held => held.CoversBlob(pattern))),
            "rpc" => wanted["lxm"].All(method => _permissions.Any(held => held.AllowsRpc(method, wanted["aud"][0]))),
            _ => false
        };
    }

    private SpacePermission[] HeldIn(SpaceReference space)
    {
        if (!_policies.TryGetValue(space.ToString(), out var policy))
            return _spaces;
        return [.. _spaces, .. policy.Grants.Where(grant => _roles.Contains(grant.Role)).SelectMany(grant => grant.Permissions).SelectMany(Expand)
            .Select(SpacePermission.Parse).OfType<SpacePermission>().Where(item => item.AllowsPlace(Group, space))];
    }

    private static bool ReadsOwn(SpacePermission permission) => permission.Has(SpaceAction.ReadSelf) || permission.Has(SpaceAction.Read);

    private string Owner(string authority)
    {
        if (authority == "self")
            return Group;
        return authority;
    }

    // Other permission sets would have to be fetched while the group's records are locked, so in a role they give nothing.
    private static IEnumerable<string> Expand(string permission)
    {
        if (!permission.StartsWith("include:", StringComparison.Ordinal))
            return [permission];
        return Sets.GetValueOrDefault(permission[8..].Split('?')[0]) ?? [];
    }

    private static Dictionary<string, string[]> ReadSets()
    {
        const string all = "&action=read&action=create&action=update&action=delete";
        const string meta = "space:org.atgrp.meta?skey=self", members = "space:org.atgrp.members?skey=self", label = "&collection=com.atproto.label.record";
        const string invites = "space:org.atgrp.inbox?authority=*&skey=self&collection=org.atgrp.invite&action=read_self&action=create&action=update&action=delete";
        const string joining = "rpc?lxm=org.atgrp.listJoinRequests&lxm=org.atgrp.denyJoinRequest";
        const string moderating = "&lxm=org.atgrp.mod.querySubjects&lxm=org.atgrp.mod.querySubjectHistory&lxm=org.atgrp.mod.updateSubject&aud=*";
        return new(StringComparer.Ordinal)
        {
            ["org.atgrp.authManageBasic"] = [meta + "&collection=org.atgrp.about" + all, members + "&collection=org.atgrp.rule" + all],
            ["org.atgrp.authManageMembers"] = [members + "&collection=org.atgrp.membership" + all, invites, joining + "&aud=*"],
            ["org.atgrp.authModerate"] =
            [
                meta + label + all, members + label + all, members + "&collection=org.atgrp.membership&action=read&action=delete", "rpc?" + moderating[1..]
            ],
            ["org.atgrp.authManageAdmin"] =
            [
                meta + "&collection=org.atgrp.about&collection=org.atgrp.config" + label + all + "&manage=update",
                members + "&collection=org.atgrp.rule&collection=org.atgrp.labeler&collection=org.atgrp.role&collection=org.atgrp.membership" + label + all + "&manage=update",
                invites, joining + moderating
            ]
        };
    }

    private static string[] Common(IReadOnlyCollection<string> left, IReadOnlyCollection<string> right)
    {
        if (left.Contains("*"))
            return right.ToArray();
        if (right.Contains("*"))
            return left.ToArray();
        return left.Intersect(right, StringComparer.Ordinal).ToArray();
    }

    private static string? Overlap(string left, string right)
    {
        if (left == "*" || left == right)
            return right;
        if (right == "*")
            return left;
        return null;
    }

    private static IReadOnlyCollection<string> OrAll(IReadOnlyCollection<string> actions)
    {
        if (actions.Count == 0)
            return ["create", "update", "delete"];
        return actions;
    }

    private static string Fields(string name, IEnumerable<string> values) => string.Join('&', values.Select(value => name + "=" + Uri.EscapeDataString(value)));

    private static SpaceReference ParseSpace(string value) => SpaceReference.TryParse(value, out var space) ? space : throw Error("InvalidRequest", "Expected a space reference.");

    internal static string[] Strings(JsonElement? record, string field)
    {
        if (record is not { ValueKind: JsonValueKind.Object } value || !value.TryGetProperty(field, out var items) || items.ValueKind != JsonValueKind.Array)
            return [];
        return items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray();
    }

    public static XRPCError Refuse(string name, string detail) => new(ResponseType.Forbidden, new ErrorDetail(name, detail));
}
