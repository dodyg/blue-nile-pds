using System.Globalization;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using Microsoft.EntityFrameworkCore;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

/// <summary>Holds the membership of someone who was admitted, or the request of someone who has to wait.</summary>
public sealed record GroupJoin(string? MembershipUri, string? MembershipCid, GroupJoinRequest? Request);

public sealed partial class SpaceWriterRepository
{
    public Task<GroupJoin> JoinGroupAsync(string member, string? invite, string? message, DateTimeOffset now, CancellationToken ct) =>
        TransactAsync(async () =>
        {
            await AssertGroupAsync(ct);
            if (await MembershipAsync(member, ct) is { } held)
                return Admitted(held);

            var invites = (await InvitesAsync(member, ct)).Where(row => !IsExpired(row, now)).Select(InviteUri).ToArray();
            if (invite is not null && !invites.Contains(invite, StringComparer.Ordinal))
                throw Error("InvalidInvite", "The group has no such invite for this account.");

            var policy = await JoinPolicyAsync(ct);
            if (invites.Length > 0 || policy == "open")
                return Admitted(await AdmitAsync(member, now, ct));

            if (await _db.GroupJoinRequests.AsNoTracking().SingleOrDefaultAsync(row => row.Did == member, ct) is { } waiting)
                return new GroupJoin(null, null, waiting);
            if (policy != "approval")
                throw Error("JoinClosed", "The group only takes people it invited.");

            var request = new GroupJoinRequest { Did = member, CreatedAt = Timestamp(now), Message = message };
            _db.GroupJoinRequests.Add(request);
            await _db.SaveChangesAsync(ct);
            return new GroupJoin(null, null, request);
        }, ct);

    public Task LeaveGroupAsync(string member, CancellationToken ct) => TransactAsync(async () =>
    {
        await AssertGroupAsync(ct);
        if (await MembershipAsync(member, ct) is null)
            throw Error("NotAMember", "The account is not a member of this group.");
        return await ApplyGroupWritesAsync(Reference(MembersSpace), [new(MembershipUri(member), SpaceWriteAction.Delete)], null, ct, member, leaving: true);
    }, ct);

    public Task RemoveJoinRequestAsync(string member, CancellationToken ct) => TransactAsync(async () =>
    {
        await AssertGroupAsync(ct);
        if (await _db.GroupJoinRequests.Where(row => row.Did == member).ExecuteDeleteAsync(ct) == 0)
            throw Error("JoinRequestNotFound", "The account has no waiting join request.");
        return true;
    }, ct);

    public async Task<List<GroupJoinRequest>> ListJoinRequestsAsync(string? cursor, int limit, CancellationToken ct)
    {
        await AssertGroupAsync(ct);
        var requests = _db.GroupJoinRequests.AsNoTracking();
        if (cursor is not null)
        {
            var parts = cursor.Split('/', 2);
            if (parts.Length != 2 || !IsDid(parts[1]) || !DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw Error("InvalidCursor", "Expected a cursor from an earlier page.");
            var (created, did) = (parts[0], parts[1]);
            requests = requests.Where(row => string.Compare(row.CreatedAt, created) < 0 ||
                row.CreatedAt == created && string.Compare(row.Did, did) > 0);
        }
        return await requests.OrderByDescending(row => row.CreatedAt).ThenBy(row => row.Did).Take(limit).ToListAsync(ct);
    }

    public static string JoinRequestCursor(GroupJoinRequest request) => $"{request.CreatedAt}/{request.Did}";

    /// <summary>A member has nothing left to wait for: an unused invite would let them back in after they were removed.</summary>
    private async Task SettleJoinAsync(string member, CancellationToken ct)
    {
        await _db.GroupJoinRequests.Where(row => row.Did == member).ExecuteDeleteAsync(ct);
        var invites = await InvitesAsync(member, ct);
        if (invites.Count == 0)
            return;

        var writes = invites.Select(row => new SpaceWrite(RecordUri(InviteUri(row)), SpaceWriteAction.Delete)).ToArray();
        await ApplyWithinTransactionAsync(Reference(invites[0].Space), writes, ct);
    }

    private async Task<SpaceRecord> AdmitAsync(string member, DateTimeOffset now, CancellationToken ct)
    {
        var space = MembersSpace;
        var roles = new SortedSet<string>(StringComparer.Ordinal) { "member" };
        foreach (var role in await _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space && row.Collection == GroupRecords.Role).ToListAsync(ct))
        {
            var value = DagCborJson.ToJsonElement(SpaceStar.ReadMap(role.Content));
            if (value.TryGetProperty("default", out var given) && given.ValueKind == JsonValueKind.True)
                roles.Add(role.Rkey);
        }

        var membership = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["$type"] = GroupRecords.Membership, ["roles"] = roles.ToArray(), ["createdAt"] = Timestamp(now)
        });
        await ApplyGroupWritesAsync(Reference(space), [new(MembershipUri(member), SpaceWriteAction.Create, membership)], null, ct);
        return (await MembershipAsync(member, ct))!;
    }

    private async Task AssertGroupAsync(CancellationToken ct)
    {
        if (!await IsGroupSpaceAsync(Reference(MembersSpace), ct))
            throw Error("GroupNotFound", "The account is not a group.");
    }

    // A policy this host doesn't know admits nobody by itself.
    private async Task<string> JoinPolicyAsync(CancellationToken ct)
    {
        var meta = $"at:space/{_did}/{GroupRecords.MetaSpace}/self";
        var config = await _db.SpaceRecords.AsNoTracking().Where(row => row.Space == meta && row.Collection == GroupRecords.Config && row.Rkey == "self")
            .Select(row => row.Content).SingleOrDefaultAsync(ct);
        if (config is null || !DagCborJson.ToJsonElement(SpaceStar.ReadMap(config)).TryGetProperty("joinPolicy", out var policy) ||
            policy.ValueKind != JsonValueKind.String)
            return "approval";
        return policy.GetString()!;
    }

    private Task<SpaceRecord?> MembershipAsync(string member, CancellationToken ct)
    {
        var (space, key) = (MembersSpace, GroupRecords.MemberKey(member));
        return _db.SpaceRecords.AsNoTracking().SingleOrDefaultAsync(row => row.Space == space && row.Collection == GroupRecords.Membership && row.Rkey == key, ct);
    }

    private Task<List<SpaceRecord>> InvitesAsync(string member, CancellationToken ct)
    {
        var inbox = $"at:space/{member}/{GroupRecords.InboxSpace}/self";
        return _db.SpaceRecords.AsNoTracking().Where(row => row.Space == inbox && row.Collection == GroupRecords.Invite).OrderBy(row => row.Rkey).ToListAsync(ct);
    }

    private static bool IsExpired(SpaceRecord invite, DateTimeOffset now) =>
        DagCborJson.ToJsonElement(SpaceStar.ReadMap(invite.Content)).TryGetProperty("expiresAt", out var expires) &&
        (expires.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(expires.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) || time <= now);

    private GroupJoin Admitted(SpaceRecord membership) =>
        new($"{membership.Space}/{_did}/{membership.Collection}/{membership.Rkey}", membership.Cid, null);

    private string InviteUri(SpaceRecord invite) => $"{invite.Space}/{_did}/{invite.Collection}/{invite.Rkey}";

    private SpaceRecordUri MembershipUri(string member) => RecordUri($"{MembersSpace}/{_did}/{GroupRecords.Membership}/{GroupRecords.MemberKey(member)}");

    private static SpaceRecordUri RecordUri(string value) =>
        SpaceRecordUri.TryParse(value, out var uri) ? uri : throw Error("InvalidRequest", "The account cannot be a member of a group.");

    private static SpaceReference Reference(string value) =>
        SpaceReference.TryParse(value, out var space) ? space : throw Error("InvalidRequest", "Expected a space reference.");

    private static string Timestamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
