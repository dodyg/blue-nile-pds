using System.Globalization;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.Xrpc;
using Microsoft.EntityFrameworkCore;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Pds.ActorStore.Spaces;

/// <summary>What a report or label is about. Space is where its label belongs: a record's own space, or the members space for an account or public record.</summary>
public sealed record ModSubject(string Uri, string Account, SpaceReference Space, string? Collection, bool IsPublic);

/// <summary>A group's moderation queue and history (https://tangled.org/atmospheregroups.org/spec, Moderation).</summary>
public sealed partial class SpaceWriterRepository
{
    public const string Report = "reportEvent";
    public const string Appeal = "appealEvent";
    public const string StatusChange = "statusEvent";
    public const string TagChange = "tagEvent";
    public const string LabelChange = "labelEvent";
    public const string Ejection = "ejectEvent";
    private const string Takedown = "!takedown";

    /// <summary>Null when it can't be something in this group.</summary>
    public ModSubject? ParseModSubject(string? uri)
    {
        if (uri is null || uri.Length > 8192)
            return null;
        if (IsDid(uri))
            return new(uri, uri, Reference(MembersSpace), null, true);
        if (SpaceRecordUri.TryParse(uri, out var record))
            return record.Space.Authority == _did ? new(uri, record.Author, record.Space, record.Collection, false) : null;

        var parts = uri.Split('/');
        if (parts.Length == 5 && parts[0] == "at:" && parts[1].Length == 0 && IsDid(parts[2]) && SpaceReference.IsNsid(parts[3]) && SpaceReference.IsKey(parts[4]))
            return new(uri, parts[2], Reference(MembersSpace), parts[3], true);
        return null;
    }

    public async Task<bool> IsMemberAsync(string did, CancellationToken ct) => await MembershipAsync(did, ct) is not null;

    public Task<GroupModEvent> ReportAsync(ModSubject subject, string? cid, string reporter, string reasonType, string? reason, string? rule, DateTimeOffset now, CancellationToken ct) =>
        TransactAsync(async () =>
        {
            await CheckLabelerAsync(subject, reasonType, ct);
            await LimitAsync(reporter, now, ct);
            return await AddEventAsync(subject.Uri, cid, subject.Account, reporter, Report, new { reasonType, reason, rule }, now, ct);
        }, ct);

    public Task<GroupModEvent> AppealAsync(ModSubject subject, string? note, DateTimeOffset now, CancellationToken ct) => TransactAsync(async () =>
    {
        var ejected = await MembershipAsync(subject.Account, ct) is null &&
            await _db.GroupModEvents.AnyAsync(row => row.Subject == subject.Uri && row.Type == Ejection, ct);
        if (!ejected && !await IsLabeledAsync(subject, ct))
            throw Error("NotAppealable", "There is no label or ejection to appeal.");

        await LimitAsync(subject.Account, now, ct);
        return await AddEventAsync(subject.Uri, null, subject.Account, subject.Account, Appeal, new { note }, now, ct);
    }, ct);

    /// <summary>Null when the subject was never in the queue.</summary>
    public Task<GroupModSubject?> UpdateModSubjectAsync(ModSubject subject, string? cid, string? status, string? note, string[] add, string[] remove, string by,
        DateTimeOffset now, CancellationToken ct) => TransactAsync(async () =>
        {
            var row = await _db.GroupModSubjects.FindAsync([subject.Uri], ct);
            if (row is null)
                return null;

            if (status is not null && status != row.Status || note is not null)
            {
                row.Status = status ?? row.Status;
                await AddEventAsync(subject.Uri, cid, subject.Account, by, StatusChange, new { status = row.Status, note }, now, ct);
            }

            var tags = row.Tags.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var added = add.Except(remove, StringComparer.Ordinal).Where(tags.Add).ToArray();
            var removed = remove.Where(tags.Remove).ToArray();
            if (added.Length > 0 || removed.Length > 0)
            {
                if (tags.Count > 100)
                    throw Error("InvalidRequest", "A subject can have up to 100 tags.");
                row.Tags = string.Concat(tags.Order(StringComparer.Ordinal).Select(tag => " " + tag)) + " ";
                await AddEventAsync(subject.Uri, cid, subject.Account, by, TagChange, new { add = OrNull(added), remove = OrNull(removed) }, now, ct);
            }
            return row;
        }, ct);

    public async Task<List<GroupModSubject>> ListModSubjectsAsync(string? status, string[] tags, string sort, string? cursor, int limit, CancellationToken ct)
    {
        var rows = _db.GroupModSubjects.AsNoTracking();
        if (status is not null)
            rows = rows.Where(row => row.Status == status);
        if (tags.Length > 0)
        {
            var matching = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tag in tags)
                matching.UnionWith(await _db.GroupModSubjects.Where(row => row.Tags.Contains(" " + tag + " ")).Select(row => row.Subject).ToListAsync(ct));
            rows = rows.Where(row => matching.Contains(row.Subject));
        }

        var (time, uri) = ("", "");
        if (cursor is not null)
        {
            var parts = cursor.Split('/', 2);
            if (parts.Length != 2 || !DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw Error("InvalidCursor", "Expected a cursor from an earlier page.");
            (time, uri) = (parts[0], parts[1]);
        }

        switch (sort)
        {
            case "updated":
                if (cursor is not null)
                    rows = rows.Where(row => string.Compare(row.UpdatedAt, time) < 0 || row.UpdatedAt == time && string.Compare(row.Subject, uri) > 0);
                rows = rows.OrderByDescending(row => row.UpdatedAt).ThenBy(row => row.Subject);
                break;
            case "newest":
                if (cursor is not null)
                    rows = rows.Where(row => string.Compare(row.CreatedAt, time) < 0 || row.CreatedAt == time && string.Compare(row.Subject, uri) > 0);
                rows = rows.OrderByDescending(row => row.CreatedAt).ThenBy(row => row.Subject);
                break;
            default:
                if (cursor is not null)
                    rows = rows.Where(row => string.Compare(row.CreatedAt, time) > 0 || row.CreatedAt == time && string.Compare(row.Subject, uri) > 0);
                rows = rows.OrderBy(row => row.CreatedAt).ThenBy(row => row.Subject);
                break;
        }
        return await rows.Take(limit).ToListAsync(ct);
    }

    /// <summary>One subject's history for moderators, or what was done to one account's for that person: without reports, tags, notes, or who acted.</summary>
    public async Task<List<GroupModEvent>> ListModEventsAsync(string? subject, string? cid, string? account, bool oldest, string? cursor, int limit, CancellationToken ct)
    {
        if (cursor is not null && !SpaceReference.IsKey(cursor))
            throw Error("InvalidCursor", "Expected a cursor from an earlier page.");

        var rows = _db.GroupModEvents.AsNoTracking();
        if (subject is not null)
            rows = rows.Where(row => row.Subject == subject);
        if (cid is not null)
            rows = rows.Where(row => row.Cid == cid);
        if (account is not null)
            rows = rows.Where(row => row.Account == account && row.Type != Report && row.Type != TagChange);
        if (oldest)
        {
            if (cursor is not null)
                rows = rows.Where(row => string.Compare(row.Id, cursor) > 0);
            return await rows.OrderBy(row => row.Id).Take(limit).ToListAsync(ct);
        }

        if (cursor is not null)
            rows = rows.Where(row => string.Compare(row.Id, cursor) < 0);
        return await rows.OrderByDescending(row => row.Id).Take(limit).ToListAsync(ct);
    }

    /// <summary>Whether a label of the group keeps this account's records out of the space. One in the members space counts in all of them.</summary>
    internal async Task<bool> IsTakenDownAsync(string account, SpaceReference reference, CancellationToken ct)
    {
        // In the members space the label itself says it, and a member's repo there only says that they are one.
        if (account == _did || reference.ToString() == MembersSpace)
            return false;
        return await HasTakedownAsync(account, reference.ToString(), ct);
    }

    private async Task<bool> HasTakedownAsync(string account, string space, CancellationToken ct)
    {
        var (members, value) = (MembersSpace, Encoding.UTF8.GetBytes(Takedown));
        var labels = await _db.SpaceRecords.FromSqlInterpolated($"SELECT * FROM space_record WHERE Space IN ({space}, {members}) AND Collection = {GroupRecords.Label} AND instr(Content, {value}) > 0")
            .AsNoTracking().Select(row => row.Content).ToListAsync(ct);
        return labels.Select(ReadLabel).Any(label => label.Value == Takedown && label.Uri == account && !label.IsExpired);
    }

    private async Task<List<(string Space, GroupLabel Label)>> TakedownLabelsAsync(CancellationToken ct)
    {
        var value = Encoding.UTF8.GetBytes(Takedown);
        var labels = await _db.SpaceRecords.FromSqlInterpolated($"SELECT * FROM space_record WHERE Space IN (SELECT Space FROM space_authority WHERE Deleted = 0) AND Collection = {GroupRecords.Label} AND instr(Content, {value}) > 0")
            .AsNoTracking().Select(row => new { row.Space, row.Content }).ToListAsync(ct);
        return labels.Select(row => (row.Space, Label: ReadLabel(row.Content))).Where(row => row.Label.Value == Takedown).ToList();
    }

    internal async Task<HashSet<string>> GetLapsedTakedownsAsync(CancellationToken ct) =>
        (await TakedownLabelsAsync(ct)).Where(row => row.Label.IsExpired).Select(row => row.Label.Uri).ToHashSet(StringComparer.Ordinal);

    /// <summary>The accounts this group's labels keep out, with each space they are kept out of.</summary>
    internal async Task<HashSet<(string Space, string Account)>> GetTakedownsAsync(CancellationToken ct)
    {
        var members = MembersSpace;
        var standing = (await TakedownLabelsAsync(ct)).Where(row => !row.Label.IsExpired).ToArray();
        if (standing.Length == 0)
            return [];

        var others = await _db.SpaceAuthorities.Where(row => !row.Deleted && row.Space != members).Select(row => row.Space).ToListAsync(ct);
        var takedowns = new HashSet<(string Space, string Account)>();
        foreach (var (space, label) in standing)
        {
            if (space == members)
                takedowns.UnionWith(others.Select(other => (other, label.Uri)));
            else
                takedowns.Add((space, label.Uri));
        }
        return takedowns;
    }

    // A label on an account may stand in any space of the group, and one on a record only beside it.
    private async Task<bool> IsLabeledAsync(ModSubject subject, CancellationToken ct)
    {
        var (space, uri) = (subject.Space.ToString(), Encoding.UTF8.GetBytes(subject.Uri));
        var labels = _db.SpaceRecords.FromSqlInterpolated($"SELECT * FROM space_record WHERE Space IN (SELECT Space FROM space_authority WHERE Deleted = 0) AND Collection = {GroupRecords.Label} AND instr(Content, {uri}) > 0")
            .AsNoTracking();
        if (subject.Collection is not null)
            labels = labels.Where(row => row.Space == space);
        return (await labels.Select(row => row.Content).ToListAsync(ct)).Select(ReadLabel).Any(label => label.Uri == subject.Uri && !label.IsExpired);
    }

    private sealed record GroupLabel(string Uri, string? Cid, string Value, bool IsExpired);

    private static GroupLabel ReadLabel(byte[] content) => ReadLabel(DagCborJson.ToJsonElement(SpaceStar.ReadMap(content)));

    private static GroupLabel ReadLabel(JsonElement value) =>
        new(Text(value, "uri") ?? "", Text(value, "cid"), Text(value, "val") ?? "",
            Text(value, "exp") is { } expires && DateTimeOffset.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) && time <= DateTimeOffset.UtcNow);

    private static string? Text(JsonElement value, string field)
    {
        if (value.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.String)
            return item.GetString();
        return null;
    }

    /// <summary>A label stays beside what it is about, so that exactly the people who can read one can read the other.</summary>
    private void ValidateLabel(SpaceReference reference, JsonElement value)
    {
        var label = ReadLabel(value);
        if (label.Value.Length is 0 or > 128 || Text(value, "cts") is null)
            throw Error("InvalidRequest", "A label needs a val and a cts.");
        if (ParseModSubject(label.Uri) is not { } subject || !subject.IsPublic && subject.Space != reference ||
            subject.IsPublic && subject.Collection is not null && reference != subject.Space)
            throw Error("InvalidRequest", "A label belongs in the space of what it is about.");
    }

    private async Task<Dictionary<string, GroupLabel>> LabelsAsync(string space, IReadOnlyList<SpaceWrite> writes, CancellationToken ct)
    {
        var keys = writes.Where(write => write.Uri.Collection == GroupRecords.Label).Select(write => write.Uri.Key).ToArray();
        if (keys.Length == 0)
            return [];
        return (await _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space && row.Collection == GroupRecords.Label && keys.Contains(row.Rkey)).ToListAsync(ct))
            .ToDictionary(row => row.Rkey, row => ReadLabel(row.Content), StringComparer.Ordinal);
    }

    // Returns the accounts whose place in the group's spaces may have changed.
    private async Task<HashSet<string>> TrackLabelsAsync(IReadOnlyList<SpaceWrite> writes, Dictionary<string, GroupLabel> before, Dictionary<string, GroupLabel> after,
        string by, CancellationToken ct)
    {
        var affected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var write in writes.Where(write => write.Uri.Collection == GroupRecords.Label).DistinctBy(write => write.Uri.Key))
        {
            var (old, next) = (before.GetValueOrDefault(write.Uri.Key), after.GetValueOrDefault(write.Uri.Key));
            if (old == next)
                continue;
            if (old is not null)
                await AddAsync(old, true);
            if (next is not null)
                await AddAsync(next, null);

            async Task AddAsync(GroupLabel label, bool? deleted)
            {
                if (ParseModSubject(label.Uri) is not { } subject)
                    return;
                if (label.Value == Takedown && subject.Collection is null)
                    affected.Add(GroupRecords.MemberKey(subject.Account));
                await AddEventAsync(subject.Uri, label.Cid, subject.Account, by, LabelChange, new { uri = write.Uri.ToString(), val = label.Value, deleted }, DateTimeOffset.UtcNow, ct);
            }
        }
        return affected;
    }

    private async Task<GroupModEvent> AddEventAsync(string subject, string? cid, string account, string by, string type, object data, DateTimeOffset now, CancellationToken ct)
    {
        var time = Timestamp(now);
        var added = new GroupModEvent
        {
            Id = TID.NextStr(), Subject = subject, Cid = cid, Account = account, CreatedAt = time, CreatedBy = by, Type = type, Json = JsonSerializer.Serialize(data, EventJson)
        };
        _db.GroupModEvents.Add(added);

        var row = await _db.GroupModSubjects.FindAsync([subject], ct);
        if (row is null)
        {
            row = new GroupModSubject { Subject = subject, Status = "open", CreatedAt = time, UpdatedAt = time };
            _db.GroupModSubjects.Add(row);
        }

        // Only someone asking for a decision opens it again. A label or an ejection is the decision.
        if (type is Report or Appeal)
            row.Status = "open";
        if (type == Report)
        {
            row.ReportCount++;
            row.Cid = cid;
        }
        row.UpdatedAt = time;
        await _db.SaveChangesAsync(ct);
        return added;
    }

    private static readonly JsonSerializerOptions EventJson = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private async Task CheckLabelerAsync(ModSubject subject, string reasonType, CancellationToken ct)
    {
        var space = MembersSpace;
        var content = await _db.SpaceRecords.AsNoTracking().Where(row => row.Space == space && row.Collection == GroupRecords.Labeler && row.Rkey == "self")
            .Select(row => row.Content).SingleOrDefaultAsync(ct);
        if (content is null)
            return;

        var labeler = DagCborJson.ToJsonElement(SpaceStar.ReadMap(content));
        var kind = "record";
        if (subject.Collection is null)
            kind = "account";
        if (!Accepts("reasonTypes", reasonType) || !Accepts("subjectTypes", kind) || subject.Collection is not null && !Accepts("subjectCollections", subject.Collection))
            throw Error("InvalidRequest", "The group doesn't take reports like this.");

        bool Accepts(string field, string value) => !labeler.TryGetProperty(field, out _) || GroupMember.Strings(labeler, field).Contains(value);
    }

    // Ten in five minutes and a hundred a day, so that one person can't flood a group's moderators.
    private async Task LimitAsync(string person, DateTimeOffset now, CancellationToken ct)
    {
        var (recent, day) = (Timestamp(now.AddMinutes(-5)), Timestamp(now.AddDays(-1)));
        var sent = await _db.GroupModEvents.Where(row => row.CreatedBy == person && (row.Type == Report || row.Type == Appeal) && string.Compare(row.CreatedAt, day) > 0)
            .Select(row => row.CreatedAt).ToListAsync(ct);
        if (sent.Count >= 100 || sent.Count(time => string.CompareOrdinal(time, recent) > 0) >= 10)
            throw new XRPCError(ResponseType.RateLimitExceeded, new ErrorDetail("RateLimitExceeded", "Too many reports. Try again later."));
    }

    private static string[]? OrNull(string[] values)
    {
        if (values.Length == 0)
            return null;
        return values;
    }
}
