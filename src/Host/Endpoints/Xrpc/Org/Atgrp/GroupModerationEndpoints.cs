using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BlueNilePds.Core.CID;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.AspNetCore.Mvc;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Endpoints.Xrpc.Org.Atgrp;

/// <summary>Reports, appeals and the moderation queue of the Atmosphere Groups hosted here. The decisions themselves are label and membership records.</summary>
public static class GroupModerationEndpoints
{
    private const string Reasons = "org.atgrp.mod.defs#reason";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static RouteGroupBuilder MapGroupModerationEndpoints(this RouteGroupBuilder group)
    {
        var personal = group.MapGroup("").WithMetadata(new RequestSizeLimitAttribute(64 * 1024)).RequireRateLimiting("repo-write");
        personal.MapPost("org.atgrp.mod.submitReport", SubmitReportAsync);
        personal.MapPost("org.atgrp.mod.submitAppeal", SubmitAppealAsync);
        personal.MapGet("org.atgrp.mod.querySelfHistory", QuerySelfHistoryAsync);

        var managed = group.MapGroup("").WithMetadata(new AccessFullAttribute(true, true, true));
        managed.MapGet("org.atgrp.mod.querySubjects", QuerySubjectsAsync);
        managed.MapGet("org.atgrp.mod.querySubjectHistory", QuerySubjectHistoryAsync);
        managed.MapPost("org.atgrp.mod.updateSubject", UpdateSubjectAsync).RequireRateLimiting("repo-write");
        return group;
    }

    private static Task<IResult> SubmitReportAsync(HttpContext context, GroupCaller caller, ActorRepositoryProvider actors, SpaceAuthorizationService authorization,
        TimeProvider clock, CancellationToken ct) => caller.HandleAsync(context, "org.atgrp.mod.submitReport", async reporter =>
        {
            var input = await GroupMembershipEndpoints.ReadAsync<ReportInput>(context, ct);
            CheckText(input.Reason);
            CheckCid(input.Cid);
            if (input.ReasonType is null || input.ReasonType.Length > 512 || !input.ReasonType.StartsWith(Reasons, StringComparison.Ordinal))
                throw Error("InvalidRequest", "Expected one of the reasons org.atgrp.mod.defs lists.");

            await using var actor = actors.Open(await caller.FindGroupAsync(input.Group));
            if (!await actor.Spaces.IsGroupAsync(ct))
                throw Error("GroupNotFound", "The account is not a group.");
            var subject = actor.Spaces.ParseModSubject(input.Subject);
            if (input.Rule is not null && actor.Spaces.ParseModSubject(input.Rule) is not { Collection: "org.atgrp.rule", Space.SpaceType: GroupRecords.MembersSpace, IsPublic: false })
                throw Error("InvalidRequest", "Expected one of the group's rules.");

            // One answer for what isn't there and what the reporter can't see, so that it gives nothing away.
            if (subject is null || subject.IsPublic && !await actor.Spaces.IsMemberAsync(subject.Account, ct) || !await MayReadAsync(subject))
                throw InvalidSubject();
            return Answer(await actor.Spaces.ReportAsync(subject, input.Cid, reporter, input.ReasonType, input.Reason, input.Rule, clock.GetUtcNow(), ct));

            async Task<bool> MayReadAsync(ModSubject item)
            {
                try
                {
                    var state = await actor.SpaceAuthority.GetAsync(item.Space, reporter, ct);
                    return (await authorization.EvaluateAsync(item.Space, state, reporter, null, ct)).Read;
                }
                catch (BlueNilePds.Pds.Xrpc.XRPCError e) when (e.Error == "SpaceNotFound")
                {
                    return false;
                }
            }
        }, ct);

    private static Task<IResult> SubmitAppealAsync(HttpContext context, GroupCaller caller, ActorRepositoryProvider actors, TimeProvider clock, CancellationToken ct) =>
        caller.HandleAsync(context, "org.atgrp.mod.submitAppeal", async person =>
        {
            var input = await GroupMembershipEndpoints.ReadAsync<AppealInput>(context, ct);
            CheckText(input.Note);
            await using var actor = actors.Open(await caller.FindGroupAsync(input.Group));
            if (!await actor.Spaces.IsGroupAsync(ct))
                throw Error("GroupNotFound", "The account is not a group.");
            if (actor.Spaces.ParseModSubject(input.Subject) is not { } subject || subject.Account != person)
                throw InvalidSubject();
            return Answer(await actor.Spaces.AppealAsync(subject, input.Note, clock.GetUtcNow(), ct));
        }, ct);

    private static Task<IResult> QuerySelfHistoryAsync(HttpContext context, GroupCaller caller, ActorRepositoryProvider actors, CancellationToken ct,
        string? group, string? subject, string? cursor, string sort = "newest", int limit = 50) =>
        caller.HandleAsync(context, "org.atgrp.mod.querySelfHistory", async person =>
        {
            CheckLimit(limit);
            await using var actor = actors.Open(await caller.FindGroupAsync(group));
            if (!await actor.Spaces.IsGroupAsync(ct))
                throw Error("GroupNotFound", "The account is not a group.");
            if (subject is not null && actor.Spaces.ParseModSubject(subject)?.Account != person)
                throw InvalidSubject();
            var events = await actor.Spaces.ListModEventsAsync(subject, null, person, sort == "oldest", cursor, limit, ct);
            return History(events, limit, true);
        }, ct);

    private static async Task<IResult> QuerySubjectsAsync(HttpContext context, ActorRepositoryProvider actors, CancellationToken ct, string? status, string? cursor,
        string sort = "oldest", int limit = 50)
    {
        CheckLimit(limit);
        CheckStatus(status);
        var tags = context.Request.Query["tags"].OfType<string>().ToArray();
        CheckTags(tags);
        var auth = context.GetAuthOutput().AccessCredentials;
        await using var actor = actors.Open(auth.Did);
        await GroupMembershipEndpoints.CheckMemberAsync(auth, actor, ct);
        var rows = await actor.Spaces.ListModSubjectsAsync(status, tags, sort, cursor, limit, ct);
        string? next = null;
        if (rows.Count == limit)
        {
            next = rows[^1].CreatedAt;
            if (sort == "updated")
                next = rows[^1].UpdatedAt;
            next += "/" + rows[^1].Subject;
        }
        return Results.Json(new { cursor = next, subjects = rows.Select(View) }, Options);
    }

    private static async Task<IResult> QuerySubjectHistoryAsync(HttpContext context, ActorRepositoryProvider actors, CancellationToken ct, string? subject, string? cid,
        string? cursor, string sort = "newest", int limit = 50)
    {
        CheckLimit(limit);
        CheckCid(cid);
        var auth = context.GetAuthOutput().AccessCredentials;
        await using var actor = actors.Open(auth.Did);
        await GroupMembershipEndpoints.CheckMemberAsync(auth, actor, ct);
        if (actor.Spaces.ParseModSubject(subject) is not { } item)
            throw InvalidSubject();
        return History(await actor.Spaces.ListModEventsAsync(item.Uri, cid, null, sort == "oldest", cursor, limit, ct), limit, false);
    }

    private static async Task<IResult> UpdateSubjectAsync(UpdateInput input, HttpContext context, ActorRepositoryProvider actors, TimeProvider clock, CancellationToken ct)
    {
        CheckText(input.Note);
        CheckCid(input.Cid);
        CheckStatus(input.Status);
        CheckTags(input.AddTags);
        CheckTags(input.RemoveTags);
        var auth = context.GetAuthOutput().AccessCredentials;
        await using var actor = actors.Open(auth.Did);
        await GroupMembershipEndpoints.CheckMemberAsync(auth, actor, ct);
        if (actor.Spaces.ParseModSubject(input.Subject) is not { } subject)
            throw InvalidSubject();
        var row = await actor.Spaces.UpdateModSubjectAsync(subject, input.Cid, input.Status, input.Note, input.AddTags ?? [], input.RemoveTags ?? [], auth.Member?.Did ?? auth.Did,
            clock.GetUtcNow(), ct) ?? throw Error("SubjectNotFound", "The subject has never been reported.");
        return Results.Json(View(row), Options);
    }

    private static IResult Answer(GroupModEvent added) => Results.Json(new { eventId = added.Id, createdAt = added.CreatedAt });

    private static IResult History(List<GroupModEvent> rows, int limit, bool personal)
    {
        string? next = null;
        if (rows.Count == limit)
            next = rows[^1].Id;
        return Results.Json(new { cursor = next, events = rows.Select(row => View(row, personal)) }, Options);
    }

    private static object View(GroupModSubject row) => new
    {
        subject = row.Subject, cid = row.Cid, status = row.Status, createdAt = row.CreatedAt, updatedAt = row.UpdatedAt, reportCount = row.ReportCount,
        tags = row.Tags.Split(' ', StringSplitOptions.RemoveEmptyEntries)
    };

    private static object View(GroupModEvent row, bool personal)
    {
        var data = JsonNode.Parse(row.Json)!.AsObject();
        data["$type"] = "org.atgrp.mod.defs#" + row.Type;
        string? by = row.CreatedBy;
        if (personal)
        {
            by = null;
            if (row.Type == SpaceWriterRepository.StatusChange)
                data.Remove("note");
        }
        return new { eventId = row.Id, createdAt = row.CreatedAt, subject = row.Subject, cid = row.Cid, createdBy = by, @event = data };
    }

    private static void CheckLimit(int limit)
    {
        if (limit is < 1 or > 100)
            throw Error("InvalidRequest", "Expected a limit from 1 through 100.");
    }

    private static void CheckStatus(string? status)
    {
        if (status is not (null or "open" or "resolved"))
            throw Error("InvalidRequest", "Expected the status open or resolved.");
    }

    private static void CheckText(string? text)
    {
        if (text is not null && (text.Length > 20000 || new StringInfo(text).LengthInTextElements > 2000))
            throw Error("InvalidRequest", "The text is too long.");
    }

    private static void CheckTags(string[]? tags)
    {
        if (tags is not null && (tags.Length > 25 || tags.Any(tag => tag is null || tag.Length is 0 or > 128 || !tag.All(c => char.IsAsciiLetterLower(c) || c == '-'))))
            throw Error("InvalidRequest", "Expected up to 25 tags of lowercase letters and hyphens.");
    }

    private static void CheckCid(string? cid)
    {
        if (cid is null)
            return;
        try
        {
            Cid.FromString(cid);
        }
        catch (Exception)
        {
            throw Error("InvalidRequest", "Expected a CID.");
        }
    }

    private static BlueNilePds.Pds.Xrpc.XRPCError InvalidSubject() => Error("InvalidSubject", "The subject isn't in this group.");

    private sealed record ReportInput([property: JsonRequired] string? Group, [property: JsonRequired] string? Subject, string? Cid, [property: JsonRequired] string? ReasonType,
        string? Reason, string? Rule);
    private sealed record AppealInput([property: JsonRequired] string? Group, [property: JsonRequired] string? Subject, string? Note);
    private sealed record UpdateInput([property: JsonRequired] string? Subject, string? Cid, string? Status, string? Note, string[]? AddTags, string[]? RemoveTags);
}
