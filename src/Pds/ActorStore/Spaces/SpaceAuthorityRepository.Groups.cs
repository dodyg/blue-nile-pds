using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using Microsoft.EntityFrameworkCore;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed partial class SpaceAuthorityRepository
{
    private static (bool Read, bool Write) GroupAccess(AuthorityPolicy policy, IReadOnlySet<string> roles)
    {
        var held = policy.Grants.Where(grant => roles.Contains(grant.Role)).ToArray();
        return (held.Any(grant => grant.Read), held.Any(grant => grant.Write));
    }

    /// <summary>Takes writers whose roles no longer grant write, or whom the group took down, out of its spaces.</summary>
    internal async Task RemoveUnauthorizedWritersAsync(string? onlySpace, IReadOnlyCollection<string>? members, CancellationToken ct)
    {
        var rolesOf = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var (row, policy) in await SpacesAsync(ct))
        {
            if (onlySpace is not null && row.Space != onlySpace)
                continue;

            var writers = await db.SpaceWriters.AsNoTracking().Where(writer => writer.Space == row.Space && !writer.Removed &&
                writer.Did != did).Select(writer => writer.Did).ToListAsync(ct);
            foreach (var writer in writers.Where(writer => members is null || members.Contains(GroupRecords.MemberKey(writer))))
            {
                if (!rolesOf.TryGetValue(writer, out var roles))
                    rolesOf[writer] = roles = await repo.GetGroupRolesAsync(writer, ct);
                if (policy.Type == Group && !GroupAccess(policy, roles).Write || await repo.IsTakenDownAsync(writer, ParseSpace(row.Space), ct))
                    await RemoveTrackedWriterAsync(row, writer, ct);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> HasMembershipsAsync(CancellationToken ct)
    {
        var members = MembersReference().ToString();
        return await db.SpaceRecords.AnyAsync(row => row.Space == members && row.Collection == GroupRecords.Membership, ct);
    }

    private static SpaceReference ParseSpace(string value) =>
        SpaceReference.TryParse(value, out var space) ? space : throw Error("InvalidRequest", "Expected a space reference.");

    private async Task<List<(SpaceAuthority Row, AuthorityPolicy Policy)>> GroupSpacesAsync(CancellationToken ct) =>
        (await SpacesAsync(ct)).Where(item => item.Policy.Type == Group).ToList();

    private async Task<List<(SpaceAuthority Row, AuthorityPolicy Policy)>> SpacesAsync(CancellationToken ct) =>
        (await db.SpaceAuthorities.Where(row => !row.Deleted).OrderBy(row => row.Space).ToListAsync(ct))
            .Select(row => (row, Parse(JsonSerializer.Deserialize<JsonElement>(row.PolicyJson))))
            .ToList();

    /// <summary>Lists each of the group's other spaces once in its members space, except the unlisted ones.</summary>
    private async Task SyncGroupIndexAsync(CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        var members = MembersReference();
        var spaces = await GroupSpacesAsync(ct);
        var row = spaces.Select(item => item.Row).SingleOrDefault(item => item.Space == members.ToString());
        if (row is null)
            return;

        var missing = spaces.Where(item => !item.Policy.Unlisted && SpaceReference.TryParse(item.Row.Space, out var reference) &&
            !SpaceWriterRepository.HoldsGroup(reference)).Select(item => item.Row.Space).ToHashSet(StringComparer.Ordinal);
        var writes = new List<SpaceWrite>();
        foreach (var entry in await db.SpaceRecords.AsNoTracking().Where(record => record.Space == row.Space &&
            record.Collection == GroupRecords.Index).OrderBy(record => record.Rkey).ToListAsync(ct))
        {
            var value = DagCborJson.ToJsonElement(SpaceStar.ReadMap(entry.Content));
            if (!value.TryGetProperty("space", out var listed) || listed.ValueKind != JsonValueKind.String || !missing.Remove(listed.GetString()!))
                writes.Add(new(ParseRecordUri(members, (GroupRecords.Index, entry.Rkey)), SpaceWriteAction.Delete));
        }
        foreach (var space in missing.Order(StringComparer.Ordinal))
        {
            writes.Add(new(ParseRecordUri(members, (GroupRecords.Index, TID.NextStr())), SpaceWriteAction.Create,
                JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    ["$type"] = GroupRecords.Index, ["space"] = space,
                    ["createdAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
                })));
        }
        if (writes.Count == 0)
            return;

        var commit = await repo.ApplyWithinTransactionAsync(members, writes, ct);
        await RecordWriterCoreAsync(row, did, commit.Rev, commit.Data, ct);
    }

    private SpaceReference MembersReference() =>
        SpaceReference.TryParse($"at:space/{did}/{GroupRecords.MembersSpace}/self", out var reference) ? reference :
            throw Error("InvalidRequest", "The account cannot hold a members space.");
}
