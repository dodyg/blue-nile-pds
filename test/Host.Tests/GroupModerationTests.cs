using System.Net;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BlueNilePds.Host.Tests.GroupSpaceTests;

namespace BlueNilePds.Host.Tests;

public class GroupModerationTests
{
    private const string Posts = "com.example.forum";
    private const string Spam = "org.atgrp.mod.defs#reasonSpam";
    private const string Label = "com.atproto.label.record";

    [Test]
    public async Task AReportGoesThroughTheQueue()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var (author, reporter) = (await MemberAsync(http, group), await MemberAsync(http, group));
        var space = await CreateSpaceAsync(http, group, Posts, Policy([Grant("member", read: true, write: true)]));
        var post = $"{space}/{author.Did}/com.example.post/one";

        var report = await AskAsync(http, reporter, "submitReport", new { group = group.Did, subject = post, reasonType = Spam, reason = "Ads" });
        await Assert.That(report.TryGetProperty("eventId", out _)).IsTrue().Because(report.GetRawText());
        await AskAsync(http, reporter, "submitReport", new { group = group.Did, subject = author.Did, reasonType = Spam });
        await AskAsync(http, reporter, "submitReport", new { group = group.Did, subject = $"at://{author.Did}/com.example.post/public", reasonType = Spam });

        var queue = await QueueAsync(http, group);
        await Assert.That(queue.Select(item => item.GetProperty("subject").GetString()!)).IsEquivalentTo(new[] { post, author.Did, $"at://{author.Did}/com.example.post/public" });
        await Assert.That(queue[0].GetProperty("status").GetString()).IsEqualTo("open");
        await Assert.That(queue[0].GetProperty("reportCount").GetInt32()).IsEqualTo(1);

        var updated = await AskAsync(http, group, "updateSubject", new { subject = post, status = "resolved", note = "Fine", addTags = new[] { "seen", "ads" } });
        await Assert.That(updated.GetProperty("status").GetString()).IsEqualTo("resolved").Because(updated.GetRawText());
        await Assert.That((await QueueAsync(http, group, "?status=open")).Length).IsEqualTo(2);
        await Assert.That((await QueueAsync(http, group, "?tags=ads&tags=other")).Single().GetProperty("subject").GetString()).IsEqualTo(post);
        await Assert.That((await QueueAsync(http, group, "?tags=ad")).Length).IsEqualTo(0);
        updated = await AskAsync(http, group, "updateSubject", new { subject = post, removeTags = new[] { "ads" } });
        await Assert.That(updated.GetProperty("tags").EnumerateArray().Single().GetString()).IsEqualTo("seen");

        // Another report opens it again.
        await AskAsync(http, reporter, "submitReport", new { group = group.Did, subject = post, reasonType = Spam });
        var again = (await QueueAsync(http, group, "?sort=updated"))[0];
        await Assert.That(again.GetProperty("subject").GetString()).IsEqualTo(post);
        await Assert.That(again.GetProperty("status").GetString()).IsEqualTo("open");
        await Assert.That(again.GetProperty("reportCount").GetInt32()).IsEqualTo(2);

        var history = await HistoryAsync(http, group, "querySubjectHistory", "?sort=oldest&subject=" + Uri.EscapeDataString(post));
        await Assert.That(string.Join(' ', history.Select(Kind))).IsEqualTo("reportEvent statusEvent tagEvent tagEvent reportEvent");
        await Assert.That(history[0].GetProperty("createdBy").GetString()).IsEqualTo(reporter.Did);
        await Assert.That(history[0].GetProperty("event").GetProperty("reason").GetString()).IsEqualTo("Ads");

        // Pages neither skip nor repeat.
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            using var page = await GetAsync(http, group, "querySubjects", "?limit=1" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
            var body = await AuthTestHelper.ReadJsonAsync(page);
            seen.AddRange(body.GetProperty("subjects").EnumerateArray().Select(item => item.GetProperty("subject").GetString()!));
            cursor = null;
            if (body.TryGetProperty("cursor", out var next))
                cursor = next.GetString();
        }
        while (cursor is not null);
        await Assert.That(seen).IsEquivalentTo(queue.Select(item => item.GetProperty("subject").GetString()!));
    }

    [Test]
    public async Task OnlySomeoneWhoCanSeeItReportsIt()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var (author, member, stranger) = (await MemberAsync(http, group), await MemberAsync(http, group), await AccountHelper.CreateAccountAsync(http));
        var hidden = await CreateSpaceAsync(http, group, Posts, Policy([Grant("admin", read: true)]));
        var open = await CreateSpaceAsync(http, group, Posts, Policy([], publicRead: true), "open");
        async Task IsAsync(string expected, AccountInfo who, object body) => await Assert.That(Error(await AskAsync(http, who, "submitReport", body))).IsEqualTo(expected);

        await IsAsync("InvalidSubject", member, new { group = group.Did, subject = $"{hidden}/{author.Did}/com.example.post/a", reasonType = Spam });
        await IsAsync("", stranger, new { group = group.Did, subject = $"{open}/{author.Did}/com.example.post/a", reasonType = Spam });
        await IsAsync("InvalidSubject", stranger, new { group = group.Did, subject = author.Did, reasonType = Spam });
        await IsAsync("InvalidSubject", member, new { group = group.Did, subject = stranger.Did, reasonType = Spam });
        await IsAsync("InvalidSubject", member, new { group = group.Did, subject = $"at:space/{group.Did}/{Posts}/missing/{author.Did}/com.example.post/a", reasonType = Spam });
        await IsAsync("InvalidSubject", member, new { group = group.Did, subject = $"at:space/{author.Did}/{Posts}/self/{author.Did}/com.example.post/a", reasonType = Spam });
        await IsAsync("InvalidSubject", member, new { group = group.Did, subject = "https://example.com", reasonType = Spam });
        await IsAsync("GroupNotFound", member, new { group = author.Did, subject = author.Did, reasonType = Spam });
        await IsAsync("InvalidRequest", member, new { group = group.Did, subject = author.Did, reasonType = "whatever" });

        await PutAsync(http, group, GroupRecords.Labeler, "self", new { policies = new { labelValues = new[] { "!hide" } }, reasonTypes = new[] { Spam }, subjectTypes = new[] { "account" } });
        await IsAsync("", member, new { group = group.Did, subject = author.Did, reasonType = Spam });
        await IsAsync("InvalidRequest", member, new { group = group.Did, subject = author.Did, reasonType = "org.atgrp.mod.defs#reasonRude" });
        await IsAsync("InvalidRequest", member, new { group = group.Did, subject = $"{open}/{author.Did}/com.example.post/a", reasonType = Spam });

        for (var count = 0; count < 9; count++)
            await IsAsync("", member, new { group = group.Did, subject = author.Did, reasonType = Spam });
        await IsAsync("RateLimitExceeded", member, new { group = group.Did, subject = author.Did, reasonType = Spam });
        await IsAsync("", await MemberAsync(http, group), new { group = group.Did, subject = author.Did, reasonType = Spam });
    }

    [Test]
    public async Task SomeoneModeratedSeesItAndCanAppeal()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var (author, reporter) = (await MemberAsync(http, group), await MemberAsync(http, group));
        async Task<string> AppealAsync(AccountInfo who, string subject) => Error(await AskAsync(http, who, "submitAppeal", new { group = group.Did, subject, note = "Please" }));

        await AskAsync(http, reporter, "submitReport", new { group = group.Did, subject = author.Did, reasonType = Spam, reason = "secret" });
        await Assert.That(await AppealAsync(author, author.Did)).IsEqualTo("NotAppealable");
        await LabelAsync(http, group, Members(group), "3jzfcijpj2z2a", author.Did, "rude");
        await AskAsync(http, group, "updateSubject", new { subject = author.Did, status = "resolved", note = "internal", addTags = new[] { "watched" } });
        await Assert.That(await AppealAsync(reporter, author.Did)).IsEqualTo("InvalidSubject");
        await Assert.That(await AppealAsync(author, author.Did)).IsEqualTo("");
        await Assert.That((await QueueAsync(http, group)).Single().GetProperty("status").GetString()).IsEqualTo("open");

        // Taken back, there is nothing to appeal.
        await DeleteAsync(http, group, Members(group), Label, "3jzfcijpj2z2a");
        await Assert.That(await AppealAsync(author, author.Did)).IsEqualTo("NotAppealable");

        // Put out, they still can. Leaving is no ejection.
        await DeleteAsync(http, group, Members(group), GroupRecords.Membership, author.Did);
        await Assert.That(await AppealAsync(author, author.Did)).IsEqualTo("");
        await AskAsync(http, reporter, "leaveGroup", new { group = group.Did });
        await Assert.That(await AppealAsync(reporter, reporter.Did)).IsEqualTo("NotAppealable");

        var mine = await HistoryAsync(http, author, "querySelfHistory", "?sort=oldest&group=" + group.Did);
        await Assert.That(string.Join(' ', mine.Select(Kind))).IsEqualTo("labelEvent statusEvent appealEvent labelEvent ejectEvent appealEvent");
        var text = string.Join('\n', mine.Select(item => item.GetRawText()));
        await Assert.That(text).DoesNotContain("createdBy").And.DoesNotContain("internal").And.DoesNotContain("secret").And.DoesNotContain(reporter.Did).And.DoesNotContain("watched");
        await Assert.That(mine[3].GetProperty("event").GetProperty("deleted").GetBoolean()).IsTrue();
        using var foreign = await GetAsync(http, reporter, "querySelfHistory", $"?group={group.Did}&subject={author.Did}");
        await Assert.That(await foreign.Content.ReadAsStringAsync()).Contains("InvalidSubject");
    }

    [Test]
    public async Task ATakedownKeepsAnAccountOutOfTheOtherSpaces()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var (author, other) = (await MemberAsync(http, group), await MemberAsync(http, group));
        var space = await CreateSpaceAsync(http, group, Posts, Policy([Grant("member", read: true, write: true)]));
        foreach (var writer in new[] { author, other })
        {
            await Assert.That(await NotifyAsync(http, writer, space)).IsTrue();
            await Assert.That(await NotifyAsync(http, writer, Members(group))).IsTrue();
        }

        await LabelAsync(http, group, Members(group), "3jzfcijpj2z2a", author.Did, "!hide");
        await Assert.That(await IsWriterAsync(group, author, space)).IsTrue().Because("only a takedown has an effect here");
        await LabelAsync(http, group, Members(group), "3jzfcijpj2z2b", author.Did, "!takedown");
        await Assert.That(await IsWriterAsync(group, author, space)).IsFalse();
        await Assert.That(await IsWriterAsync(group, author, Members(group))).IsTrue();
        await Assert.That(await IsWriterAsync(group, other, space)).IsTrue();
        await Assert.That(await NotifyAsync(http, author, space)).IsFalse();

        await DeleteAsync(http, group, Members(group), Label, "3jzfcijpj2z2b");
        await Assert.That(await NotifyAsync(http, author, space)).IsTrue();
        await Assert.That(await IsWriterAsync(group, author, space)).IsTrue();
    }

    [Test]
    public async Task ALiftedTakedownListsTheWriterWhereTheirRepoIs()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var (author, late) = (await MemberAsync(http, group), await MemberAsync(http, group));
        var space = await CreateSpaceAsync(http, group, Posts, Policy([Grant("member", read: true, write: true)]));
        await Assert.That(await NotifyAsync(http, author, space)).IsTrue();
        await LabelAsync(http, group, Members(group), "3jzfcijpj2z2a", author.Did, "!takedown");
        await LabelAsync(http, group, Members(group), "3jzfcijpj2z2b", late.Did, "!takedown");

        var (written, first) = (TID.NextStr(), TID.NextStr());
        await Assert.That(await NotifyAsync(http, author, space, written)).IsFalse();
        await Assert.That(await NotifyAsync(http, late, space, first)).IsFalse();
        await Assert.That((await WriterAsync(group, author, space))!.Removed).IsTrue();
        await Assert.That(await WriterAsync(group, late, space)).IsNull().Because("someone who was never listed isn't listed as removed");

        await DeleteAsync(http, group, Members(group), Label, "3jzfcijpj2z2a");
        await DeleteAsync(http, group, Members(group), Label, "3jzfcijpj2z2b");
        await Assert.That(await RevAsync(group, author, space)).IsEqualTo(written);
        await Assert.That(await RevAsync(group, late, space)).IsEqualTo(first);

        // A label in the space itself, gone with everything else the group cleared there.
        await LabelAsync(http, group, space, "3jzfcijpj2z2c", author.Did, "!takedown");
        await Assert.That(await IsWriterAsync(group, author, space)).IsFalse();
        await OkAsync(http, group, "clearRecords", new { space, repo = group.Did });
        await Assert.That(await RevAsync(group, author, space)).IsEqualTo(written);
    }

    [Test]
    public async Task ALapsedTakedownListsTheWriterAgain()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var author = await MemberAsync(http, group);
        var space = await CreateSpaceAsync(http, group, Posts, Policy([Grant("member", read: true, write: true)]));
        await Assert.That(await NotifyAsync(http, author, space)).IsTrue();
        var expires = DateTimeOffset.UtcNow.AddSeconds(4);
        await LabelAsync(http, group, Members(group), "3jzfcijpj2z2a", author.Did, "!takedown", expires);
        var written = TID.NextStr();
        await Assert.That(await NotifyAsync(http, author, space, written)).IsFalse();
        await DispatchAsync(group);
        await Assert.That(await IsWriterAsync(group, author, space)).IsFalse();

        await Task.Delay(expires - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(200));
        await DispatchAsync(group);
        await Assert.That(await RevAsync(group, author, space)).IsEqualTo(written);
    }

    [Test]
    public async Task AnAppealNeedsALabelThatStillStands()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var author = await MemberAsync(http, group);
        var (cleared, deleted) = (await CreateSpaceAsync(http, group, Posts, Policy([]), "cleared"), await CreateSpaceAsync(http, group, Posts, Policy([]), "deleted"));
        async Task<string> AppealAsync(string subject) => Error(await AskAsync(http, author, "submitAppeal", new { group = group.Did, subject }));
        string Post(string space) => $"{space}/{author.Did}/com.example.post/one";

        await LabelAsync(http, group, cleared, "3jzfcijpj2z2a", Post(cleared), "!hide");
        await LabelAsync(http, group, deleted, "3jzfcijpj2z2b", Post(deleted), "!hide");
        await Assert.That(await AppealAsync(Post(cleared))).IsEqualTo("");
        await Assert.That(await AppealAsync(Post(deleted))).IsEqualTo("");
        await OkAsync(http, group, "clearRecords", new { space = cleared, repo = group.Did });
        await OkAsync(http, group, "deleteSpace", new { space = deleted });
        await Assert.That(await AppealAsync(Post(cleared))).IsEqualTo("NotAppealable");
        await Assert.That(await AppealAsync(Post(deleted))).IsEqualTo("NotAppealable");

        // A group that moved here brought its labels, but not the queue's history.
        await LabelAsync(http, group, Members(group), "3jzfcijpj2z2c", author.Did, "rude");
        using (var scope = Factory.Services.CreateScope())
        {
            await using var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(group.Did);
            await actor.Repo.Blob.Db.GroupModEvents.ExecuteDeleteAsync();
        }
        await Assert.That(await AppealAsync(author.Did)).IsEqualTo("");
        await LabelAsync(http, group, Members(group), "3jzfcijpj2z2c", author.Did, "rude", DateTimeOffset.UtcNow.AddDays(-1));
        await Assert.That(await AppealAsync(author.Did)).IsEqualTo("NotAppealable");
    }

    [Test]
    public async Task ALabelStaysBesideWhatItIsAbout()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var author = await MemberAsync(http, group);
        var space = await CreateSpaceAsync(http, group, Posts, Policy([Grant("member", read: true, write: true)]));
        var post = $"{space}/{author.Did}/com.example.post/one";
        await LabelAsync(http, group, space, "3jzfcijpj2z2a", post, "!hide");
        await Assert.That(await LabelErrorAsync(http, group, Members(group), "3jzfcijpj2z2c", post)).IsEqualTo("InvalidRequest");
        await Assert.That(await LabelErrorAsync(http, group, space, "3jzfcijpj2z2d", $"at://{author.Did}/com.example.post/public")).IsEqualTo("InvalidRequest");
        await Assert.That(await LabelErrorAsync(http, group, space, "3jzfcijpj2z2e", "https://example.com")).IsEqualTo("InvalidRequest");
    }

    [Test]
    public async Task TheQueueIsForModeratorsOnly()
    {
        using var http = Factory.CreateClient();
        var group = await CreateGroupAsync(http);
        var member = await MemberAsync(http, group);
        foreach (var method in new[] { "querySubjects", "querySubjectHistory?subject=" + member.Did })
        {
            // A person's own session asks about their own account, which is no group.
            using var own = await GetAsync(http, member, method.Split('?')[0], method.Contains('?') ? "?" + method.Split('?')[1] : "");
            await Assert.That(await own.Content.ReadAsStringAsync()).DoesNotContain(group.Did);
            using var anonymous = await http.GetAsync("/xrpc/org.atgrp.mod." + method);
            await Assert.That(anonymous.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        }
        await Assert.That(Error(await AskAsync(http, group, "updateSubject", new { subject = member.Did, status = "resolved" }))).IsEqualTo("SubjectNotFound");
        await Assert.That(Error(await AskAsync(http, group, "updateSubject", new { subject = member.Did, addTags = new[] { "Not Valid" } }))).IsEqualTo("InvalidRequest");
    }

    private static async Task<AccountInfo> MemberAsync(HttpClient http, AccountInfo group)
    {
        var member = await AccountHelper.CreateAccountAsync(http);
        await SetRolesAsync(http, group, member, "member");
        return member;
    }

    private static Dictionary<string, object> Record(string uri, string val) => new Dictionary<string, object> { ["$type"] = Label, ["uri"] = uri, ["val"] = val, ["cts"] = CreatedAt };

    private static Task LabelAsync(HttpClient http, AccountInfo group, string space, string rkey, string uri, string val, DateTimeOffset? expires = null)
    {
        var record = Record(uri, val);
        if (expires is { } time)
            record["exp"] = time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        return OkAsync(http, group, "putRecord", new { space, repo = group.Did, collection = Label, rkey, record });
    }

    private static async Task<string?> RevAsync(AccountInfo group, AccountInfo writer, string space)
    {
        if (await WriterAsync(group, writer, space) is { Removed: false } row)
            return row.RepoRev;
        return null;
    }

    private static async Task DispatchAsync(AccountInfo group)
    {
        using var scope = Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SpaceFederationService>().DispatchAsync(group.Did, CancellationToken.None);
    }

    private static Task<string?> LabelErrorAsync(HttpClient http, AccountInfo group, string space, string rkey, string uri) =>
        ErrorAsync(http, group, "putRecord", new { space, repo = group.Did, collection = Label, rkey, record = Record(uri, "!hide") });

    private static Task DeleteAsync(HttpClient http, AccountInfo group, string space, string collection, string rkey) =>
        OkAsync(http, group, "deleteRecord", new { space, repo = group.Did, collection, rkey });

    private static async Task<JsonElement> AskAsync(HttpClient http, AccountInfo who, string method, object body)
    {
        var name = "org.atgrp.mod." + method;
        if (method == "leaveGroup")
            name = "org.atgrp." + method;
        using var request = AuthTestHelper.CreateJsonRequest(HttpMethod.Post, "/xrpc/" + name, body).WithAuth("Bearer " + who.AccessJwt);
        request.Headers.Add("atproto-proxy", TestWebAppFactory.ServiceDid + "#atgrp");
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (text.Length == 0)
            text = "{}";
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static Task<HttpResponseMessage> GetAsync(HttpClient http, AccountInfo who, string method, string query)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/xrpc/org.atgrp.mod." + method + query).WithAuth("Bearer " + who.AccessJwt);
        request.Headers.Add("atproto-proxy", TestWebAppFactory.ServiceDid + "#atgrp");
        return http.SendAsync(request);
    }

    private static async Task<JsonElement[]> QueueAsync(HttpClient http, AccountInfo group, string query = "")
    {
        using var response = await GetAsync(http, group, "querySubjects", query);
        return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("subjects").EnumerateArray().ToArray();
    }

    private static async Task<JsonElement[]> HistoryAsync(HttpClient http, AccountInfo who, string method, string query)
    {
        using var response = await GetAsync(http, who, method, query);
        return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("events").EnumerateArray().ToArray();
    }

    private static string Kind(JsonElement item) => item.GetProperty("event").GetProperty("$type").GetString()!.Split('#')[1];

    private static string Error(JsonElement answer)
    {
        if (answer.TryGetProperty("error", out var error))
            return error.GetString()!;
        return "";
    }
}
