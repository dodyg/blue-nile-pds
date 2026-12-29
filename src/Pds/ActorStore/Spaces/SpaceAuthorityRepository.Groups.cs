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

    /// <summary>
    /// Brings the writer sets in line with who may write now. Someone who lost access is held out: their row keeps its digest and follows their
    /// repo, so that they are listed again where it is by then. A writer removed on purpose has no digest, and waits for their next write.
    /// </summary>
    internal async Task SyncWritersAsync(string? onlySpace, IReadOnlyCollection<string>? members, CancellationToken ct)
    {
        foreach (var (row, writer, returns) in await ReviewWritersAsync(onlySpace, members, false, ct))
        {
            if (returns)
                await ListWriterAsync(row, (await db.SpaceWriters.FindAsync([row.Space, writer], ct))!, ct);
            else
                await RemoveTrackedWriterAsync(row, writer, true, ct);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Lists writers again whose takedown has lapsed, which no write announces. Runs every few seconds, so it only looks at those.</summary>
    public async Task RestoreWritersAsync(CancellationToken ct)
    {
        if (!await db.SpaceWriters.AnyAsync(writer => writer.Removed && writer.Digest != null, ct))
            return;
        var lapsed = await repo.GetLapsedTakedownsAsync(ct);
        if (lapsed.Count == 0)
            return;

        var returning = await ReviewWritersAsync(null, lapsed.Select(GroupRecords.MemberKey).ToHashSet(), true, ct);
        if (returning.Count > 0)
            await MutateAsync(ParseSpace(returning[0].Row.Space),
                (_, token) => SyncWritersAsync(null, returning.Select(item => GroupRecords.MemberKey(item.Writer)).ToHashSet(), token), ct);
    }

    // Reads everything it needs once, however many writers and spaces there are.
    private async Task<List<(SpaceAuthority Row, string Writer, bool Returns)>> ReviewWritersAsync(string? onlySpace, IReadOnlyCollection<string>? members,
        bool heldOnly, CancellationToken ct)
    {
        var spaces = (await SpacesAsync(ct)).Where(item => onlySpace is null || item.Row.Space == onlySpace).ToDictionary(item => item.Row.Space);
        var names = spaces.Keys.ToArray();
        var rows = db.SpaceWriters.AsNoTracking().Where(writer => EF.Parameter(names).Contains(writer.Space) && writer.Did != did &&
            (!writer.Removed || writer.Digest != null));
        if (heldOnly)
            rows = rows.Where(writer => writer.Removed);
        if (members is not null)
        {
            var dids = members.SelectMany(GroupRecords.MemberDids).ToArray();
            rows = rows.Where(writer => EF.Parameter(dids).Contains(writer.Did));
        }
        var writers = await rows.Select(writer => new { writer.Space, writer.Did, writer.Removed }).ToListAsync(ct);
        if (writers.Count == 0)
            return [];

        var accounts = writers.Select(writer => writer.Did).Distinct(StringComparer.Ordinal).ToArray();
        var takedowns = await repo.GetTakedownsAsync(ct);
        var roles = await repo.GetGroupRolesAsync(accounts, ct);
        var listed = (await db.SpaceMembers.AsNoTracking().Where(member => EF.Parameter(names).Contains(member.Space) && EF.Parameter(accounts).Contains(member.Did))
            .ToListAsync(ct)).ToDictionary(member => (member.Space, member.Did), member => member.Write);

        var changes = new List<(SpaceAuthority Row, string Writer, bool Returns)>();
        foreach (var writer in writers)
        {
            var (row, policy) = spaces[writer.Space];
            var down = takedowns.Contains((writer.Space, writer.Did));
            var write = policy.Type switch
            {
                Group => GroupAccess(policy, roles[writer.Did]).Write,
                Member => listed.GetValueOrDefault((writer.Space, writer.Did), policy.PublicWrite),
                // Only its managing app knows. It let them in before the takedown.
                Managed => true,
                _ => false
            };
            if (writer.Removed && write && !down)
                changes.Add((row, writer.Did, true));
            else if (!writer.Removed && (down || !write))
                changes.Add((row, writer.Did, false));
        }
        return changes;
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
    private async Task SyncGroupIndexAsync(CancellationToken ct, bool importing = false)
    {
        await db.SaveChangesAsync(ct);
        var members = MembersReference();
        var spaces = await GroupSpacesAsync(ct);
        var row = spaces.Select(item => item.Row).SingleOrDefault(item => item.Space == members.ToString());
        if (row is null)
            return;

        // While a group moves here, an indexed space that this host doesn't know may still be on its way.
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (importing)
            known = await db.SpaceAuthorities.Select(item => item.Space).ToHashSetAsync(ct);
        var missing = spaces.Where(item => !item.Policy.Unlisted && SpaceReference.TryParse(item.Row.Space, out var reference) &&
            !SpaceWriterRepository.HoldsGroup(reference)).Select(item => item.Row.Space).ToHashSet(StringComparer.Ordinal);
        var writes = new List<SpaceWrite>();
        foreach (var entry in await db.SpaceRecords.AsNoTracking().Where(record => record.Space == row.Space &&
            record.Collection == GroupRecords.Index).OrderBy(record => record.Rkey).ToListAsync(ct))
        {
            var value = DagCborJson.ToJsonElement(SpaceStar.ReadMap(entry.Content));
            string? space = null;
            if (value.TryGetProperty("space", out var listed) && listed.ValueKind == JsonValueKind.String)
                space = listed.GetString()!;
            if (space is null || !missing.Remove(space) && (!importing || known.Contains(space)))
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
