using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using ComAtproto.Space;
using Microsoft.EntityFrameworkCore;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed partial class SpaceWriterRepository
{
    /// <summary>Runs in the write's transaction. The argument holds the changed members' keys, or null when any member may be affected.</summary>
    internal Func<IReadOnlyCollection<string>?, CancellationToken, Task>? GroupAccessChanged { get; set; }

    private string MembersSpace => $"at:space/{_did}/{GroupRecords.MembersSpace}/self";

    /// <summary>The roles a member holds in this account's group. A role without a role record grants nothing.</summary>
    internal async Task<IReadOnlySet<string>> GetGroupRolesAsync(string memberDid, CancellationToken ct) => (await GetGroupRolesAsync([memberDid], ct))[memberDid];

    internal async Task<Dictionary<string, IReadOnlySet<string>>> GetGroupRolesAsync(IReadOnlyCollection<string> dids, CancellationToken ct)
    {
        var space = MembersSpace;
        var keys = dids.Select(GroupRecords.MemberKey).ToArray();
        var records = _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space);
        var memberships = await records.Where(row => row.Collection == GroupRecords.Membership && EF.Parameter(keys).Contains(row.Rkey))
            .ToDictionaryAsync(row => row.Rkey, row => row.Content, ct);
        var defined = new HashSet<string>();
        if (memberships.Count > 0)
            defined = await records.Where(row => row.Collection == GroupRecords.Role).Select(row => row.Rkey).ToHashSetAsync(ct);

        var roles = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var member in dids)
        {
            var held = new HashSet<string>(StringComparer.Ordinal);
            if (memberships.TryGetValue(GroupRecords.MemberKey(member), out var membership))
                held.UnionWith(GroupRecords.StoredRoles(membership, "roles").Where(defined.Contains));
            roles[member] = held;
        }
        return roles;
    }

    public async Task<bool> IsGroupMemberAsync(string memberDid, CancellationToken ct) => await MembershipAsync(memberDid, ct) is not null;

    public Task<bool> IsGroupAsync(CancellationToken ct) => IsGroupSpaceAsync(Reference(MembersSpace), ct);

    /// <summary>Null when the account isn't a member, or this isn't a group.</summary>
    public async Task<GroupMember?> GetGroupMemberAsync(string memberDid, CancellationToken ct)
    {
        if (!await IsGroupAsync(ct) || await MembershipAsync(memberDid, ct) is null)
            return null;

        var space = MembersSpace;
        var roles = await GetGroupRolesAsync(memberDid, ct);
        var records = await _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space && row.Collection == GroupRecords.Role && roles.Contains(row.Rkey))
            .Select(row => row.Content).ToListAsync(ct);
        var policies = await _db.SpaceAuthorities.AsNoTracking().Where(row => !row.Deleted).ToDictionaryAsync(row => row.Space,
            row => Parse(JsonSerializer.Deserialize<JsonElement>(row.PolicyJson)), ct);
        return new GroupMember(_did, memberDid, roles, records.SelectMany(record => GroupRecords.StoredRoles(record, "canAssign")),
            records.SelectMany(record => GroupRecords.StoredRoles(record, "permissions")), policies);
    }

    /// <summary>For something they do as the group, in one of its spaces or, without one, in its public repo.</summary>
    public async Task<GroupMember> RequireGroupMemberAsync(string memberDid, SpaceReference? space, CancellationToken ct)
    {
        var member = await GetGroupMemberAsync(memberDid, ct) ?? throw GroupMember.Refuse("Forbidden", "You are no longer a member of this group.");
        if (await HasTakedownAsync(memberDid, space?.ToString() ?? MembersSpace, ct))
            throw GroupMember.Refuse("Forbidden", "This group has taken down your account.");
        return member;
    }

    // Measured against the roles from before the write, so a batch can't first give its author more.
    private async Task CheckMemberWritesAsync(GroupMember member, IReadOnlyList<SpaceWrite> writes, CancellationToken ct)
    {
        var space = MembersSpace;
        foreach (var write in writes.Where(write => write.Uri.Space.ToString() == space && write.Uri.Collection is GroupRecords.Role or GroupRecords.Membership))
        {
            var (collection, key) = (write.Uri.Collection, write.Uri.Key);
            var content = await _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space && row.Collection == collection && row.Rkey == key)
                .Select(row => row.Content).SingleOrDefaultAsync(ct);
            JsonElement? before = null;
            if (content is not null)
                before = DagCborJson.ToJsonElement(SpaceStar.ReadMap(content));
            JsonElement? after = null;
            if (write.Action != SpaceWriteAction.Delete)
                after = write.Value;

            if (collection == GroupRecords.Role)
                member.CheckRole(key, before, after);
            else
                member.CheckMembership(GroupMember.Strings(before, "roles"), GroupMember.Strings(after, "roles"));
        }

        // Keeping someone out, or letting them back in, takes what putting them out takes.
        foreach (var write in writes.Where(write => write.Uri.Space.Authority == _did && write.Uri.Collection == GroupRecords.Label))
        {
            var labels = (await LabelsAsync(write.Uri.Space.ToString(), [write], ct)).Values.ToList();
            if (write.Action != SpaceWriteAction.Delete && write.Value is { ValueKind: JsonValueKind.Object } value)
                labels.Add(ReadLabel(value));
            foreach (var account in labels.Where(label => label.Value == Takedown && IsDid(label.Uri)).Select(label => label.Uri).Distinct(StringComparer.Ordinal))
                member.CheckMembership(await GetGroupRolesAsync(account, ct), []);
        }
    }

    internal async Task<bool> IsGroupSpaceAsync(SpaceReference reference, CancellationToken ct)
    {
        if (reference.Authority != _did)
            return false;

        var space = reference.ToString();
        var policy = await _db.SpaceAuthorities.AsNoTracking().Where(row => row.Space == space && !row.Deleted)
            .Select(row => row.PolicyJson).SingleOrDefaultAsync(ct);
        return policy is not null && Parse(JsonSerializer.Deserialize<JsonElement>(policy)).Type == Group;
    }

    internal static bool HoldsGroup(SpaceReference reference) =>
        reference.SpaceType is GroupRecords.MetaSpace or GroupRecords.MembersSpace && reference.Key == "self";

    private async Task<DefsCommit> ApplyGroupWritesAsync(SpaceReference reference, IReadOnlyList<SpaceWrite> writes,
        Action<SpaceWrite>? authorize, CancellationToken ct, string? by = null, bool leaving = false)
    {
        var labels = await LabelsAsync(reference.ToString(), writes, ct);
        var moderated = writes.Any(write => write.Uri.Collection == GroupRecords.Label) && await IsGroupAsync(ct);
        if (moderated)
        {
            foreach (var write in writes)
            {
                if (write.Uri.Collection == GroupRecords.Label && write.Action != SpaceWriteAction.Delete && write.Value is { ValueKind: JsonValueKind.Object } value)
                    ValidateLabel(reference, value);
            }
        }

        var commit = await ApplyGovernedWritesAsync(reference, writes, authorize, by ?? _did, leaving, ct);
        if (moderated)
        {
            var affected = await TrackLabelsAsync(writes, labels, await LabelsAsync(reference.ToString(), writes, ct), by ?? _did, ct);
            if (affected.Count > 0 && GroupAccessChanged is { } changed)
                await changed(affected, ct);
        }
        return commit;
    }

    private async Task<DefsCommit> ApplyGovernedWritesAsync(SpaceReference reference, IReadOnlyList<SpaceWrite> writes, Action<SpaceWrite>? authorize, string by, bool leaving,
        CancellationToken ct)
    {
        var governed = await IsGroupSpaceAsync(reference, ct);
        if (governed)
        {
            foreach (var write in writes)
            {
                if (write.Uri.Collection == GroupRecords.Index)
                    throw Error("InvalidRequest", "Only the group host can change the space index.");
                if (write.Action != SpaceWriteAction.Delete && write.Value is { ValueKind: JsonValueKind.Object } value)
                    GroupRecords.Validate(write.Uri.Collection, write.Uri.Key, value);
            }
        }

        var roles = writes.Any(write => write.Uri.Collection == GroupRecords.Role);
        var members = writes.Where(write => write.Uri.Collection == GroupRecords.Membership).Select(write => write.Uri.Key).ToHashSet();
        var labels = governed && writes.Any(write => write.Uri.Collection == GroupRecords.Label);
        if (reference.ToString() != MembersSpace || !roles && !labels && members.Count == 0)
            return await ApplyWithinTransactionAsync(reference, writes, ct, authorize);

        var admin = GroupAdmin.None;
        if (governed)
            admin = await FindGroupAdminAsync(ct);
        var changed = await DefinedRolesAsync(writes, ct);
        var before = await MembershipKeysAsync(members, ct);
        var commit = await ApplyWithinTransactionAsync(reference, writes, ct, authorize);
        changed.SymmetricExceptWith(await DefinedRolesAsync(writes, ct));
        if (governed)
            await RequireGroupAdminAsync(admin, ct);

        if (governed)
        {
            // What counts is where a batch ends: one may take a membership away and give it back.
            var after = await MembershipKeysAsync(members, ct);
            foreach (var key in before.Union(after).ToArray())
            {
                foreach (var member in GroupRecords.MemberDids(key))
                    await SettleJoinAsync(member, ct);
                if (!after.Contains(key) && !leaving)
                {
                    var member = GroupRecords.MemberDid(key);
                    await AddEventAsync(member, null, member, by, Ejection, new { }, DateTimeOffset.UtcNow, ct);
                }
            }
        }

        // Whether a role exists decides about access, and what it holds doesn't.
        if (changed.Count > 0)
        {
            var space = MembersSpace;
            foreach (var row in await _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space && row.Collection == GroupRecords.Membership)
                .Select(row => new { row.Rkey, row.Content }).ToListAsync(ct))
            {
                if (GroupRecords.StoredRoles(row.Content, "roles").Any(changed.Contains))
                    members.Add(row.Rkey);
            }
        }
        if (members.Count > 0 && GroupAccessChanged is { } sync)
            await sync(members, ct);
        return commit;
    }

    private Task<HashSet<string>> MembershipKeysAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var space = MembersSpace;
        return _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space && row.Collection == GroupRecords.Membership && EF.Parameter(keys).Contains(row.Rkey))
            .Select(row => row.Rkey).ToHashSetAsync(ct);
    }

    private async Task<HashSet<string>> DefinedRolesAsync(IReadOnlyList<SpaceWrite> writes, CancellationToken ct)
    {
        var space = MembersSpace;
        var keys = writes.Where(write => write.Uri.Collection == GroupRecords.Role).Select(write => write.Uri.Key).ToArray();
        if (keys.Length == 0)
            return [];
        return await _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space && row.Collection == GroupRecords.Role && keys.Contains(row.Rkey))
            .Select(row => row.Rkey).ToHashSetAsync(ct);
    }

    /// <summary>The most any one member can do to keep the group governed. One the group has taken down can do nothing.</summary>
    internal async Task<GroupAdmin> FindGroupAdminAsync(CancellationToken ct)
    {
        var space = MembersSpace;
        var policy = await _db.SpaceAuthorities.AsNoTracking().Where(row => row.Space == space && !row.Deleted).Select(row => row.PolicyJson).SingleOrDefaultAsync(ct);
        if (policy is null)
            return GroupAdmin.None;

        var policies = new Dictionary<string, AuthorityPolicy> { [space] = Parse(JsonSerializer.Deserialize<JsonElement>(policy)) };
        var records = _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space);
        var roles = await records.Where(row => row.Collection == GroupRecords.Role).ToDictionaryAsync(row => row.Rkey, row => row.Content, ct);
        var assigners = roles.Where(role => GroupRecords.StoredRoles(role.Value, "canAssign").Contains("*")).Select(role => role.Key).ToHashSet(StringComparer.Ordinal);
        var best = GroupAdmin.None;
        if (assigners.Count == 0)
            return best;

        var takenDown = (await TakedownLabelsAsync(ct)).Where(row => row.Space == space && !row.Label.IsExpired).Select(row => row.Label.Uri).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var row in records.Where(row => row.Collection == GroupRecords.Membership).Select(row => new { row.Rkey, row.Content }).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (takenDown.Count > 0 && GroupRecords.MemberDids(row.Rkey).Any(takenDown.Contains))
                continue;
            var held = GroupRecords.StoredRoles(row.Content, "roles").Where(roles.ContainsKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (!held.Any(assigners.Contains) || !seen.Add(string.Join(' ', held)))
                continue;

            best = GroupAdmin.Assigns;
            var member = new GroupMember(_did, "", held, ["*"], held.SelectMany(role => GroupRecords.StoredRoles(roles[role], "permissions")), policies);
            if (new[] { GroupRecords.Role, GroupRecords.Membership }.All(collection =>
                member.MayWrite(Reference(space), SpaceAction.Create, collection) && member.MayWrite(Reference(space), SpaceAction.Update, collection)))
                return GroupAdmin.Governs;
        }
        return best;
    }

    internal async Task RequireGroupAdminAsync(GroupAdmin before, CancellationToken ct)
    {
        if (before != GroupAdmin.None && await FindGroupAdminAsync(ct) < before)
            throw Error("LastAdmin", "The group must keep at least one member who can assign every role and change its roles and memberships.");
    }
}

/// <summary>Assigns may give every role, but not write the records that do it. Governs may do both.</summary>
internal enum GroupAdmin
{
    None,
    Assigns,
    Governs
}
