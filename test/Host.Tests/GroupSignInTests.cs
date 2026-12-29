using System.Net;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static BlueNilePds.Host.Tests.GroupSpaceTests;

namespace BlueNilePds.Host.Tests;

public class GroupSignInTests
{
    private const string App = "https://app.example/client.json";
    private const string Callback = "https://app.example/callback";
    private const string Posts = "com.example.forum";
    private const string Admin = "space:org.atgrp.meta?collection=org.atgrp.about&collection=org.atgrp.config&manage=update " +
        "space:org.atgrp.members?collection=org.atgrp.role&collection=org.atgrp.membership&collection=org.atgrp.rule&manage=update " +
        "rpc?lxm=org.atgrp.listJoinRequests&lxm=org.atgrp.denyJoinRequest&aud=*";
    private const string Spaces = "space:*?collection=*&manage=create&manage=update&manage=delete";
    private const string Everything = "atproto transition:generic transition:email repo:* blob:*/* account:email?action=manage account:repo?action=manage identity:* " +
        "rpc:com.example.read?aud=* space:com.example.forum?authority=* space:org.atgrp.inbox?authority=*&collection=org.atgrp.invite " + Admin + " " + Spaces;

    private const string Moderating = "space:org.atgrp.members?collection=com.atproto.label.record&collection=org.atgrp.membership " +
        "rpc?lxm=org.atgrp.listJoinRequests&lxm=org.atgrp.mod.querySubjects&lxm=org.atgrp.mod.querySubjectHistory&lxm=org.atgrp.mod.updateSubject&aud=*";

    private static readonly string[] FullRole = ["include:org.atgrp.authManageAdmin", "repo:*", "blob:*/*", Spaces];
    private static readonly AppDirectory Apps = new();
    private static readonly Lazy<WebApplicationFactory<Program>> Groups = new(() => Start("groups.example"));
    private static readonly Lazy<WebApplicationFactory<Program>> People = new(() => Start("people.example"));

    private static WebApplicationFactory<Program> Start(string host)
    {
        lock (Apps)
        {
            Apps.Documents[App] = AppDirectory.Metadata(App, Callback, Everything + " " + Moderating);
            return Apps.Hosts[host] = Apps.Attach(new HandleFactory(new Dictionary<string, string?>
            {
                ["Config:PDS_GROUPS_ENABLED"] = "true", ["Config:PDS_HOSTNAME"] = host, ["Config:PDS_SERVICE_HANDLE_DOMAINS:0"] = "." + host.Split('.')[0] + ".test"
            }));
        }
    }

    private static HttpClient Http(Lazy<WebApplicationFactory<Program>>? host = null) => (host ?? Groups).Value.CreateClient(new() { AllowAutoRedirect = false });
    private static OAuthTestClient NewApp(HttpClient http) => new(http, App, Callback) { Address = "https://groups.example" };
    private static Task<AccountInfo> PersonAsync(HttpClient http, string host = "groups") => AccountHelper.CreateAccountAsync(http, handle: $"p{Guid.NewGuid().ToString("N")[..12]}.{host}.test");

    /// <summary>A group with one member, whose role has what is given here.</summary>
    private static async Task<(AccountInfo Group, AccountInfo Member)> GroupAsync(HttpClient http, string[] permissions, params string[] canAssign) =>
        await GroupAsync(http, "groups", permissions, canAssign);

    private static async Task<(AccountInfo Group, AccountInfo Member)> GroupAsync(HttpClient http, string host, string[] permissions, string[] canAssign)
    {
        var (group, member) = (await PersonAsync(http, host), await PersonAsync(http, host));
        await CreateSpaceAsync(http, group, GroupRecords.MetaSpace, Policy([], publicRead: true));
        await CreateSpaceAsync(http, group, GroupRecords.MembersSpace, Policy([Grant("member", read: true, write: true)]));
        await PutAsync(http, group, GroupRecords.Role, "admin", new { canAssign = new[] { "*" }, permissions = FullRole });
        await PutAsync(http, group, GroupRecords.Role, "member", new { @default = true });
        await PutAsync(http, group, GroupRecords.Role, "tested", new { canAssign, permissions });
        await SetRolesAsync(http, group, await PersonAsync(http, host), "admin", "member");
        await SetRolesAsync(http, group, member, "member", "tested");
        return (group, member);
    }

    [Test]
    public async Task AnOwnerWritesAsTheGroupUntilTheirRoleIsTaken()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, FullRole, "*");
        using var app = NewApp(http);
        var answer = await app.SignInAsMemberAsync(group.Handle, member, Everything);
        await Assert.That(answer.GetProperty("sub").GetString()).IsEqualTo(group.Did);
        await Assert.That(answer.GetProperty("member").GetString()).IsEqualTo(member.Did);
        await Assert.That(answer.GetProperty("scope").GetString()).DoesNotContain("identity:").And.DoesNotContain("account:").And.DoesNotContain("transition:email");

        await OkAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)));
        await OkAsync(await SetAsync(app, group, GroupRecords.Role, "helper", new { permissions = new[] { "repo:com.example.post" }, canAssign = new[] { "member" } }));
        await OkAsync(await app.CallAsync("com.atproto.space.createSpace", new { spaceType = Posts, skey = "self", policy = Policy([Grant("member", read: true)]) }));
        await OkAsync(await app.CallAsync("com.atproto.space.updateSpace", new { space = Members(group), policy = Policy([Grant("member", read: true, write: true), Grant("helper", read: true)]) }));
        await OkAsync(await app.CallAsync("com.atproto.server.getServiceAuth", query: "?aud=did:web:api.example&lxm=com.example.read"));
        await OkAsync(await app.CallAsync("org.atgrp.listJoinRequests"));
        await Assert.That((await app.RenewAsync()).Status).IsEqualTo(HttpStatusCode.OK);
        await OkAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)));

        await OkAsync(await SetAsync(app, group, "org.atgrp.rule", "3jzfcijpj2z2a", new { text = "Be kind." }));

        // The same token, one role less.
        await SetRolesAsync(http, group, member, "member");
        await RefusedAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)), "Forbidden");
        await RefusedAsync(await SetAsync(app, group, GroupRecords.Role, "helper", new { }), "NotAssignable");
        await RefusedAsync(await SetAsync(app, group, "org.atgrp.rule", "3jzfcijpj2z2a", new { text = "Be rude." }), "Forbidden");
        await RefusedAsync(await app.CallAsync("com.atproto.server.getServiceAuth", query: "?aud=did:web:api.example&lxm=com.example.read"), "Forbidden");
        await RefusedAsync(await app.CallAsync("org.atgrp.listJoinRequests"), "Forbidden");
        await RefusedAsync(await app.CallAsync("com.atproto.space.deleteSpace", new { space = $"at:space/{group.Did}/{Posts}/self" }), "Forbidden");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LeavingEndsTheSessionForGood(bool byThemselves)
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, FullRole, "*");
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, "atproto repo:*");
        if (byThemselves)
        {
            using var leave = AuthTestHelper.CreateJsonRequest(HttpMethod.Post, "/xrpc/org.atgrp.leaveGroup", new { group = group.Did }).WithAuth("Bearer " + member.AccessJwt);
            leave.Headers.Add("atproto-proxy", "did:web:groups.example#atgrp");
            await OkAsync(await http.SendAsync(leave));
        }
        else
        {
            await GroupSpaceTests.OkAsync(http, group, "deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = member.Did });
        }

        // Back in, but the app has to ask again.
        await SetRolesAsync(http, group, member, "member", "tested");
        using var refused = await app.CallAsync("com.atproto.server.getSession");
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await app.RenewAsync()).Body.GetProperty("error").GetString()).IsEqualTo("invalid_grant");
    }

    [Test]
    public async Task GivingAMembershipBackInOneBatchIsNoEjection()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, FullRole, "*");
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, "atproto repo:*");
        var delete = new Dictionary<string, object> { ["$type"] = "com.atproto.space.applyWrites#delete", ["collection"] = GroupRecords.Membership, ["rkey"] = member.Did };
        var create = (Dictionary<string, object>)Write(GroupRecords.Membership, member.Did, Membership("member", "tested"));
        create["$type"] = "com.atproto.space.applyWrites#create";
        await GroupSpaceTests.OkAsync(http, group, "applyWrites", new { space = Members(group), repo = group.Did, writes = new[] { delete, create } });
        await OkAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)));
        await Assert.That(await EventsAsync(group, member)).DoesNotContain(SpaceWriterRepository.Ejection);

        await GroupSpaceTests.OkAsync(http, group, "applyWrites", new { space = Members(group), repo = group.Did, writes = new[] { delete } });
        using var refused = await app.CallAsync("com.atproto.repo.createRecord", Post(group));
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await EventsAsync(group, member)).Contains(SpaceWriterRepository.Ejection);
    }

    private static async Task<string[]> EventsAsync(AccountInfo group, AccountInfo member)
    {
        using var scope = Groups.Value.Services.CreateScope();
        await using var actor = scope.ServiceProvider.GetRequiredService<BlueNilePds.Pds.ActorStore.ActorRepositoryProvider>().Open(group.Did);
        return (await actor.Spaces.ListModEventsAsync(member.Did, null, null, false, null, 100, default)).Select(item => item.Type).ToArray();
    }

    [Test]
    [Arguments("takendown")]
    [Arguments("suspended")]
    [Arguments("deactivated")]
    public async Task AMemberWhoseAccountIsClosedStopsActingForTheGroup(string status)
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, FullRole, "*");
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, "atproto repo:*");
        async Task<string> MemberPageAsync()
        {
            using var other = NewApp(http);
            var uri = (await other.PushAsync("atproto repo:*", hint: group.Handle)).Body.GetProperty("request_uri").GetString()!;
            using var page = await other.PostPageAsync("/oauth/authorize/member", ("request_uri", uri), ("identifier", member.Handle), ("password", member.Password!));
            return await page.Content.ReadAsStringAsync();
        }

        await SetStatusAsync(member, status, true);
        await RefusedAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)), "InvalidToken");
        await RefusedAsync(await app.CallAsync("com.atproto.server.getSession"), "InvalidToken");
        await Assert.That((await app.RenewAsync()).Body.GetProperty("error").GetString()).IsEqualTo("invalid_grant");
        await Assert.That(await MemberPageAsync()).Contains("role=\"alert\"").And.DoesNotContain("name=\"ticket\"");

        // Nothing was taken from them for good.
        await SetStatusAsync(member, status, false);
        await Assert.That((await app.RenewAsync()).Status).IsEqualTo(HttpStatusCode.OK);
        await OkAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)));
        await Assert.That(await MemberPageAsync()).Contains("name=\"ticket\"");
    }

    private static async Task SetStatusAsync(AccountInfo account, string status, bool closed)
    {
        using var scope = Groups.Value.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueNilePds.Pds.AccountManager.Db.AccountManagerDb>();
        var actor = db.Actors.Single(item => item.Did == account.Did);
        DateTime? since = null;
        string? takedown = null;
        if (closed)
            (since, takedown) = (DateTime.UtcNow, "test");
        switch (status)
        {
            case "takendown": actor.TakedownRef = takedown; break;
            case "suspended": actor.SuspendedAt = since; break;
            default: actor.DeactivatedAt = since; break;
        }
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task SomeoneWhoMovedAwaySignsInAtTheirNewServer()
    {
        using var http = Http();
        using var home = Http(People);
        var (group, _) = await GroupAsync(http, []);
        var person = await PersonAsync(home, "people");
        await SetRolesAsync(http, group, person, "member", "admin");
        // What is left here of the account.
        using (var scope = Groups.Value.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueNilePds.Pds.AccountManager.AccountRepository>()
                .CreateAccountAsync(person.Did, person.Handle, person.Email, "password-from-before", "bafy", "3jzfcijpj2z2a", null, true);
            await Assert.That(await scope.ServiceProvider.GetRequiredService<BlueNilePds.Host.Services.OAuth.GroupSignIn>().MayActAsync(person.Did, default)).IsTrue();
        }

        using var app = NewApp(http);
        async Task<string> PageAsync(string identifier, string password)
        {
            app.Verifier = OAuthTestClient.NewId();
            var uri = (await app.PushAsync("atproto repo:*", hint: group.Handle)).Body.GetProperty("request_uri").GetString()!;
            using var page = await app.PostPageAsync("/oauth/authorize/member", ("request_uri", uri), ("identifier", identifier), ("password", password));
            return await page.Content.ReadAsStringAsync();
        }

        await Assert.That(await PageAsync(person.Did, "")).Contains("Sign in at people.example");
        await Assert.That(await PageAsync(person.Email!, "password-from-before")).Contains("Your account is on another server.").And.DoesNotContain("name=\"ticket\"");
    }

    [Test]
    public async Task ATakedownInTheGroupStopsAMemberFromWritingAsIt()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, FullRole, "*");
        await CreateSpaceAsync(http, group, Posts, Policy([Grant("member", read: true, write: true)]), "one");
        await CreateSpaceAsync(http, group, Posts, Policy([Grant("member", read: true, write: true)]), "two");
        string Space(string key) => $"at:space/{group.Did}/{Posts}/{key}";
        object InSpace(string key) => new { space = Space(key), repo = group.Did, collection = "com.example.post", record = new Dictionary<string, object> { ["$type"] = "com.example.post" } };
        Task LabelAsync(string space) => GroupSpaceTests.OkAsync(http, group, "putRecord", new
        {
            space, repo = group.Did, collection = GroupRecords.Label, rkey = "3jzfcijpj2z2a",
            record = Typed(GroupRecords.Label, new { uri = member.Did, val = "!takedown", cts = CreatedAt })
        });
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, Everything);
        await OkAsync(await app.CallAsync("com.atproto.space.createRecord", InSpace("one")));

        await LabelAsync(Space("one"));
        await RefusedAsync(await app.CallAsync("com.atproto.space.createRecord", InSpace("one")), "Forbidden");
        await OkAsync(await app.CallAsync("com.atproto.space.createRecord", InSpace("two")));
        await OkAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)));

        await LabelAsync(Members(group));
        await RefusedAsync(await app.CallAsync("com.atproto.space.createRecord", InSpace("two")), "Forbidden");
        await RefusedAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)), "Forbidden");
        await RefusedAsync(await app.CallAsync("com.atproto.space.deleteSpace", new { space = Space("two") }), "Forbidden");
        await RefusedAsync(await DeleteAsync(app, group, GroupRecords.Label, "3jzfcijpj2z2a"), "Forbidden");
        await OkAsync(await app.CallAsync("com.atproto.space.getSpace", query: "?space=" + Uri.EscapeDataString(Space("two"))));

        await GroupSpaceTests.OkAsync(http, group, "deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Label, rkey = "3jzfcijpj2z2a" });
        await OkAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)));
    }

    [Test]
    public async Task AModeratorTakesDownOnlyThoseTheyCouldPutOut()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, ["include:org.atgrp.authModerate"], "member");
        var (owner, plain) = (await PersonAsync(http), await PersonAsync(http));
        await SetRolesAsync(http, group, owner, "member", "admin");
        await SetRolesAsync(http, group, plain, "member");
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, "atproto " + Moderating);
        Task<HttpResponseMessage> LabelAsync(string key, AccountInfo who, string value) =>
            SetAsync(app, group, GroupRecords.Label, key, new { uri = who.Did, val = value, cts = CreatedAt });

        await RefusedAsync(await LabelAsync("3jzfcijpj2z2a", owner, "!takedown"), "NotAssignable");
        await OkAsync(await LabelAsync("3jzfcijpj2z2a", owner, "!hide"));
        await RefusedAsync(await LabelAsync("3jzfcijpj2z2a", owner, "!takedown"), "NotAssignable");
        await OkAsync(await LabelAsync("3jzfcijpj2z2b", plain, "!takedown"));
        await OkAsync(await DeleteAsync(app, group, GroupRecords.Label, "3jzfcijpj2z2b"));

        // Nor do they undo what the group decided about someone above them.
        await PutAsync(http, group, GroupRecords.Label, "3jzfcijpj2z2c", new { uri = owner.Did, val = "!takedown", cts = CreatedAt });
        await RefusedAsync(await DeleteAsync(app, group, GroupRecords.Label, "3jzfcijpj2z2c"), "NotAssignable");
        await RefusedAsync(await LabelAsync("3jzfcijpj2z2c", plain, "!hide"), "NotAssignable");
    }

    [Test]
    public async Task TheLastAdminCannotBeTakenDown()
    {
        using var http = Http();
        var (group, first) = await GroupAsync(http, []);
        var second = await PersonAsync(http);
        await SetRolesAsync(http, group, second, "member", "admin");
        object Takedown(string did, string key) => new
        {
            space = Members(group), repo = group.Did, collection = GroupRecords.Label, rkey = key, record = Typed(GroupRecords.Label, new { uri = did, val = "!takedown", cts = CreatedAt })
        };
        Task<HttpResponseMessage> AskAsync(string method, object body) =>
            http.SendAsync(AuthTestHelper.CreateJsonRequest(HttpMethod.Post, "/xrpc/com.atproto.space." + method, body).WithAuth("Bearer " + group.AccessJwt));

        var admins = await AdminsAsync(group);
        await Assert.That(admins.Length).IsEqualTo(2);
        await OkAsync(await AskAsync("putRecord", Takedown(admins[0], "3jzfcijpj2z2a")));
        await RefusedAsync(await AskAsync("putRecord", Takedown(admins[1], "3jzfcijpj2z2b")), "LastAdmin");
        await RefusedAsync(await AskAsync("deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = admins[1] }), "LastAdmin");
        await OkAsync(await AskAsync("putRecord", Takedown(first.Did, "3jzfcijpj2z2b")));
        await OkAsync(await AskAsync("deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Label, rkey = "3jzfcijpj2z2a" }));
        await OkAsync(await AskAsync("putRecord", Takedown(admins[1], "3jzfcijpj2z2b")));
    }

    private static async Task<string[]> AdminsAsync(AccountInfo group)
    {
        using var scope = Groups.Value.Services.CreateScope();
        await using var actor = scope.ServiceProvider.GetRequiredService<BlueNilePds.Pds.ActorStore.ActorRepositoryProvider>().Open(group.Did);
        SpaceReference.TryParse(Members(group), out var space);
        var records = await actor.Spaces.ListRecordsAsync(space, GroupRecords.Membership, null, 100, false, default);
        return records.Where(record => System.Text.Encoding.UTF8.GetString(record.Content).Contains("admin", StringComparison.Ordinal)).Select(record => record.Rkey).ToArray();
    }

    [Test]
    public async Task ATakenDownMemberDoesNothingForTheGroup()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, FullRole, "*");
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, Everything + " " + Moderating);
        Task<HttpResponseMessage> UploadAsync() => app.CallAsync("com.atproto.repo.uploadBlob", content: new StringContent("a file", System.Text.Encoding.UTF8, "text/plain"));
        await OkAsync(await UploadAsync());
        await OkAsync(await app.CallAsync("org.atgrp.listJoinRequests"));

        await PutAsync(http, group, GroupRecords.Label, "3jzfcijpj2z2a", new { uri = member.Did, val = "!takedown", cts = CreatedAt });
        await RefusedAsync(await UploadAsync(), "Forbidden");
        await RefusedAsync(await app.CallAsync("org.atgrp.mod.updateSubject", new { subject = member.Did, status = "resolved" }), "Forbidden");
        await RefusedAsync(await app.CallAsync("org.atgrp.denyJoinRequest", new { member = member.Did }), "Forbidden");
        await RefusedAsync(await app.CallAsync("org.atgrp.listJoinRequests"), "Forbidden");
        await RefusedAsync(await app.CallAsync("org.atgrp.mod.querySubjects"), "Forbidden");
        await RefusedAsync(await app.CallAsync("org.atgrp.mod.querySubjectHistory", query: "?subject=" + member.Did), "Forbidden");
    }

    [Test]
    public async Task ASessionSurvivesWhenTheMembersAccountCannotBeChecked()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, FullRole, "*");
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, "atproto repo:*");
        await SetStatusAsync(member, "deactivated", true);
        using (var scope = Groups.Value.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<BlueNilePds.Core.Identity.IDidCache>().ClearEntryAsync(member.Did);
        HandleFactory.Down[member.Did] = true;
        try
        {
            using (var call = await app.CallAsync("com.atproto.repo.createRecord", Post(group)))
                await Assert.That(call.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
            var (status, body) = await app.RenewAsync();
            await Assert.That(status).IsEqualTo(HttpStatusCode.ServiceUnavailable);
            await Assert.That(body.GetProperty("error").GetString()).IsEqualTo("temporarily_unavailable");
        }
        finally
        {
            HandleFactory.Down.TryRemove(member.Did, out _);
        }

        await Assert.That((await app.RenewAsync()).Body.GetProperty("error").GetString()).IsEqualTo("invalid_grant").Because("now it is known to be closed");
        await SetStatusAsync(member, "deactivated", false);
        await Assert.That((await app.RenewAsync()).Status).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task AManagerAddsNobodyToASpaceTheyCannotRead()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, ["space:*?manage=update"]);
        var other = await PersonAsync(http);
        var space = await CreateSpaceAsync(http, group, "com.example.closed", new Dictionary<string, object> { ["$type"] = AuthorityPolicy.Member });
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, Everything);
        Task<HttpResponseMessage> PutMemberAsync(AccountInfo who, bool read, bool write) =>
            app.CallAsync("com.atproto.memberspace.putMembers", new { space, members = new[] { new { did = who.Did, read, write } } });

        await RefusedAsync(await PutMemberAsync(member, true, true), "ScopeNotHeld");
        await RefusedAsync(await PutMemberAsync(other, false, true), "ScopeNotHeld");
        using (var given = AuthTestHelper.CreateJsonRequest(HttpMethod.Post, "/xrpc/com.atproto.memberspace.putMembers", new { space, members = new[] { new { did = other.Did, read = true, write = true } } })
            .WithAuth("Bearer " + group.AccessJwt))
            await OkAsync(await http.SendAsync(given));
        // Taking access away is what they may do.
        await OkAsync(await PutMemberAsync(other, true, false));
        await RefusedAsync(await PutMemberAsync(other, true, true), "ScopeNotHeld");
        await OkAsync(await app.CallAsync("com.atproto.memberspace.removeMembers", new { space, dids = new[] { other.Did } }));
    }

    [Test]
    public async Task WhoeverManagesMembersSeesTheInvites()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, ["include:org.atgrp.authManageMembers"], "member");
        var (_, plain) = await GroupAsync(http, []);
        await SetRolesAsync(http, group, plain, "member");
        var person = await PersonAsync(http);
        var inbox = $"at:space/{person.Did}/{GroupRecords.InboxSpace}/self";
        const string scope = "atproto space:org.atgrp.inbox?authority=*&collection=org.atgrp.invite";
        using var app = NewApp(http);
        var granted = (await app.SignInAsMemberAsync(group.Handle, member, scope)).GetProperty("scope").GetString()!;
        await Assert.That(granted).Contains("action=read_self").And.DoesNotContain("action=read&");
        await OkAsync(await app.CallAsync("com.atproto.space.createRecord",
            new { space = inbox, repo = group.Did, collection = GroupRecords.Invite, record = Typed(GroupRecords.Invite, new { createdAt = CreatedAt }) }));

        var query = $"?space={Uri.EscapeDataString(inbox)}&repo={group.Did}&collection={GroupRecords.Invite}";
        using (var records = await app.CallAsync("com.atproto.space.listRecords", query: query))
            await Assert.That(await records.Content.ReadAsStringAsync()).Contains(GroupRecords.Invite);
        using (var spaces = await app.CallAsync("com.atproto.space.listSpaces", query: "?spaceType=" + GroupRecords.InboxSpace))
            await Assert.That(await spaces.Content.ReadAsStringAsync()).Contains(inbox);
        using (var delegation = await app.CallAsync("com.atproto.space.getDelegationToken", query: "?space=" + Uri.EscapeDataString(inbox)))
            await Assert.That(delegation.IsSuccessStatusCode).IsFalse();

        using var others = NewApp(http);
        await others.SignInAsMemberAsync(group.Handle, plain, scope);
        using var hidden = await others.CallAsync("com.atproto.space.listRecords", query: query);
        await Assert.That(hidden.IsSuccessStatusCode).IsFalse();
    }

    [Test]
    public async Task NobodyGivesMoreThanTheyHold()
    {
        using var http = Http();
        // May edit roles, members and policies, but only assign two roles, and holds one public collection.
        var (group, member) = await GroupAsync(http, ["include:org.atgrp.authManageAdmin", "repo:com.example.post", "space:*?manage=create"], "member", "helper");
        await PutAsync(http, group, GroupRecords.Role, "helper", new { });
        var (other, boss) = (await PersonAsync(http), await PersonAsync(http));
        await SetRolesAsync(http, group, other, "member");
        await SetRolesAsync(http, group, boss, "admin");
        var forum = await CreateSpaceAsync(http, group, Posts, Policy([Grant("admin", read: true, write: true)]));
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, Everything);

        // What they may do.
        await OkAsync(await SetAsync(app, group, GroupRecords.Role, "helper", new { permissions = new[] { "repo:com.example.post?action=create" }, canAssign = new[] { "member" } }));
        await OkAsync(await SetAsync(app, group, GroupRecords.Membership, other.Did, Membership("member", "helper")));
        await OkAsync(await SetAsync(app, group, GroupRecords.Membership, other.Did, Membership("member")));

        // Roles.
        foreach (var (role, record, error) in new (string, object, string)[]
        {
            ("tested", new { canAssign = new[] { "*" } }, "NotAssignable"), ("tested", new { permissions = FullRole }, "NotAssignable"), ("admin", new { }, "NotAssignable"),
            ("brand-new", new { }, "NotAssignable"), ("helper", new { canAssign = new[] { "*" } }, "NotAssignable"), ("helper", new { canAssign = new[] { "admin" } }, "NotAssignable"),
            ("helper", new { permissions = new[] { "repo:*" } }, "ScopeNotHeld"), ("helper", new { permissions = new[] { "repo:com.example.other" } }, "ScopeNotHeld"),
            ("helper", new { permissions = new[] { "blob:*/*" } }, "ScopeNotHeld"), ("helper", new { permissions = new[] { "space:*?collection=*" } }, "ScopeNotHeld"),
            ("helper", new { permissions = new[] { "space:*?manage=delete" } }, "ScopeNotHeld"), ("helper", new { permissions = new[] { "rpc:com.example.read?aud=*" } }, "ScopeNotHeld"),
            ("helper", new { permissions = new[] { "identity:*" } }, "ScopeNotHeld"), ("helper", new { permissions = new[] { "include:com.example.unknownSet" } }, "ScopeNotHeld"),
            ("helper", new { permissions = new[] { "space:com.example.other?authority=*&action=read_self" } }, "ScopeNotHeld"),
            ("helper", new { permissions = new[] { "transition:generic" } }, "ScopeNotHeld"), ("helper", new { permissions = new[] { "nonsense" } }, "ScopeNotHeld")
        })
            await RefusedAsync(await SetAsync(app, group, GroupRecords.Role, role, record), error);
        await RefusedAsync(await DeleteAsync(app, group, GroupRecords.Role, "admin"), "NotAssignable");

        // Members.
        await RefusedAsync(await SetAsync(app, group, GroupRecords.Membership, member.Did, Membership("member", "tested", "admin")), "NotAssignable");
        await RefusedAsync(await SetAsync(app, group, GroupRecords.Membership, member.Did, Membership("member")), "NotAssignable");
        await OkAsync(await SetAsync(app, group, GroupRecords.Membership, boss.Did, Membership("admin", "member")));
        await RefusedAsync(await DeleteAsync(app, group, GroupRecords.Membership, boss.Did), "NotAssignable");

        // In one batch, the first write doesn't count for the second.
        var writes = new[] { Write(GroupRecords.Role, "helper", new { canAssign = new[] { "member", "helper" }, permissions = new[] { "repo:com.example.post" } }),
            Write(GroupRecords.Membership, member.Did, Membership("member", "tested", "helper", "admin")) };
        await RefusedAsync(await app.CallAsync("com.atproto.space.applyWrites", new { space = Members(group), repo = group.Did, writes }), "NotAssignable");

        // Policies.
        async Task PolicyAsync(string space, string error, params object[] grants) =>
            await RefusedAsync(await app.CallAsync("com.atproto.space.updateSpace", new { space, policy = Policy(grants) }), error);
        var standing = Grant("member", read: true, write: true);
        await PolicyAsync(Members(group), "NotAssignable", standing, Grant("tested", read: true));
        await PolicyAsync(Members(group), "ScopeNotHeld", standing, new { role = "helper", read = true, permissions = new[] { "space:org.atgrp.members?collection=*" } });
        await PolicyAsync(forum, "NotAuthorized", Grant("admin", read: true, write: true), Grant("helper", read: true));
        await RefusedAsync(await app.CallAsync("com.atproto.space.updateSpace", new { space = Members(group), policy = new Dictionary<string, object> { ["$type"] = AuthorityPolicy.Personal } }), "Forbidden");
        await RefusedAsync(await app.CallAsync("com.atproto.space.createSpace",
            new { spaceType = Posts, skey = "mine", policy = Policy([new { role = "tested", permissions = new[] { "space:com.example.forum?collection=*" } }]) }), "ScopeNotHeld");
        await RefusedAsync(await app.CallAsync("com.atproto.space.getDelegationToken", query: "?space=" + Uri.EscapeDataString(forum)), "Forbidden");
        await RefusedAsync(await app.CallAsync("com.atproto.space.getSpace", query: "?space=" + Uri.EscapeDataString(forum)), "Forbidden");
        using var listed = await app.CallAsync("com.atproto.space.listSpaces", query: "?spaceDid=" + group.Did);
        await Assert.That(await listed.Content.ReadAsStringAsync()).Contains("org.atgrp.members").And.DoesNotContain(Posts);
    }

    [Test]
    public async Task ASpacesPolicyLetsARoleActAsTheGroupThereOnly()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, []);
        object Pins(string name) => new { role = "tested", read = true, permissions = new[] { "space:com.example.forum?collection=com.example.pin&action=create" } };
        var first = await CreateSpaceAsync(http, group, Posts, Policy([Pins("first")]), "first");
        var second = await CreateSpaceAsync(http, group, Posts, Policy([Grant("tested", read: true)]), "second");
        using var app = NewApp(http);
        var scope = (await app.SignInAsMemberAsync(group.Handle, member, "atproto repo:* " + Spaces)).GetProperty("scope").GetString()!;
        await Assert.That(scope).Contains("collection=com.example.pin&action=create").And.Contains("skey=first").And.DoesNotContain("repo").And.DoesNotContain("manage");

        object Pin(string space, string collection = "com.example.pin") => new { space, repo = group.Did, collection, record = new Dictionary<string, object> { ["$type"] = collection } };
        await OkAsync(await app.CallAsync("com.atproto.space.createRecord", Pin(first)));
        await RefusedAsync(await app.CallAsync("com.atproto.space.createRecord", Pin(first, "com.example.post")), "NotAuthorized");
        await RefusedAsync(await app.CallAsync("com.atproto.space.createRecord", Pin(second)), "NotAuthorized");
    }

    [Test]
    public async Task AModeratorWorksTheQueueAndNothingElse()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, ["include:org.atgrp.authModerate"], "member");
        var author = await PersonAsync(http);
        await SetRolesAsync(http, group, author, "member");
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, "atproto " + Moderating);

        var label = new Dictionary<string, object> { ["uri"] = author.Did, ["val"] = "!hide", ["cts"] = CreatedAt };
        await OkAsync(await SetAsync(app, group, "com.atproto.label.record", "3jzfcijpj2z2a", label));
        await OkAsync(await app.CallAsync("org.atgrp.mod.updateSubject", new { subject = author.Did, status = "resolved" }));
        using (var history = await app.CallAsync("org.atgrp.mod.querySubjectHistory", query: "?subject=" + author.Did))
            await Assert.That(await history.Content.ReadAsStringAsync()).Contains($"\"createdBy\":\"{member.Did}\"").And.DoesNotContain($"\"createdBy\":\"{group.Did}\"");
        await RefusedAsync(await app.CallAsync("org.atgrp.listJoinRequests"), "ScopeMissing");
        foreach (var spelling in new[] { "org.atgrp.listJoinRequests/", "ORG.atgrp.listjoinrequests", "app.bsky.actor.getPreferences/", "app.bsky.actor.getpreferences" })
            await RefusedAsync(await app.CallAsync(spelling), "ScopeMissing");
        await RefusedAsync(await SetAsync(app, group, GroupRecords.Membership, author.Did, Membership("member", "tested")), "NotAssignable");
        await RefusedAsync(await SetAsync(app, group, GroupRecords.Membership, member.Did, Membership("member", "tested")), "NotAuthorized");
        await OkAsync(await DeleteAsync(app, group, GroupRecords.Membership, author.Did));

        await SetRolesAsync(http, group, member, "member");
        await RefusedAsync(await app.CallAsync("org.atgrp.mod.querySubjects"), "Forbidden");
    }

    [Test]
    public async Task HiddenSpacesAreNotListedEvenByTheCursor()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, [], "member");
        foreach (var key in new[] { "a-hidden", "b-open", "c-hidden", "d-open", "e-hidden" })
        {
            var role = "admin";
            if (key.EndsWith("open", StringComparison.Ordinal))
                role = "member";
            await CreateSpaceAsync(http, group, "com.example.forum", Policy([Grant(role, read: true)]), key);
        }

        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, Everything);
        var (seen, cursor) = (new List<string>(), (string?)null);
        do
        {
            var query = "?limit=1&spaceType=com.example.forum&spaceDid=" + group.Did;
            if (cursor is not null)
                query += "&cursor=" + Uri.EscapeDataString(cursor);
            using var page = await app.CallAsync("com.atproto.space.listSpaces", query: query);
            var text = await page.Content.ReadAsStringAsync();
            await Assert.That(page.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(text);
            await Assert.That(text).DoesNotContain("hidden");
            var body = JsonSerializer.Deserialize<JsonElement>(text);
            seen.AddRange(body.GetProperty("spaces").EnumerateArray().Select(item => item.GetRawText()));
            cursor = null;
            if (body.TryGetProperty("cursor", out var next))
                cursor = next.GetString();
        }
        while (cursor is not null);
        await Assert.That(seen.Count).IsEqualTo(2);
        await Assert.That(string.Join(' ', seen)).Contains("b-open").And.Contains("d-open");
    }

    // Asked for everything, by someone who holds everything: the account itself stays out of reach.
    [Test]
    public async Task AGroupSessionNeverReachesTheAccountItself()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, [.. FullRole, "identity:*", "account:email?action=manage", "account:repo?action=manage"], "*");
        using var app = NewApp(http);
        await app.SignInAsMemberAsync(group.Handle, member, Everything);
        foreach (var method in new[]
        {
            "com.atproto.identity.updateHandle", "com.atproto.identity.requestPlcOperationSignature", "com.atproto.identity.signPlcOperation", "com.atproto.server.requestAccountDelete",
            "com.atproto.server.deactivateAccount", "com.atproto.server.activateAccount", "com.atproto.server.createAppPassword", "com.atproto.server.updateEmail",
            "com.atproto.repo.importRepo", "com.atproto.space.clearRecords", "com.atproto.space.importRepo", "com.atproto.space.importSpaceMeta"
        })
        {
            using var response = await app.CallAsync(method, new { });
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden).Because(method);
        }

        using var session = await app.CallAsync("com.atproto.server.getSession");
        var text = await session.Content.ReadAsStringAsync();
        await Assert.That(text).Contains(group.Did).And.DoesNotContain(group.Email!);
    }

    [Test]
    public async Task OnlyAMemberWhoSignedInCanApprove()
    {
        using var http = Http();
        var (group, member) = await GroupAsync(http, ["repo:*"]);
        var stranger = await PersonAsync(http);
        using var app = NewApp(http);
        var uri = (await app.PushAsync("atproto repo:* identity:*", hint: group.Handle)).Body.GetProperty("request_uri").GetString()!;
        using var opened = await app.OpenAsync(uri);
        await Assert.That(await opened.Content.ReadAsStringAsync()).Contains("This account is a group").And.DoesNotContain("type=\"password\"");

        async Task<string> PageAsync(string who, string password)
        {
            using var page = await app.PostPageAsync("/oauth/authorize/member", ("request_uri", uri), ("identifier", who), ("password", password));
            return await page.Content.ReadAsStringAsync();
        }

        await Assert.That(await PageAsync(member.Handle, "")).Contains("type=\"password\"");
        await Assert.That(await PageAsync(member.Handle, "wrong")).Contains("role=\"alert\"");
        await Assert.That(await PageAsync(stranger.Handle, stranger.Password!)).Contains("a member of @" + group.Handle).And.DoesNotContain("ticket");
        foreach (var ticket in new[] { "made-up", "x" })
        {
            using var forged = await app.PostPageAsync("/oauth/authorize/consent", ("request_uri", uri), ("ticket", ticket), ("decision", "approve"));
            await Assert.That(forged.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        }
        using (var direct = await app.DecideAsync(uri, member.Handle, member.Password!))
            await Assert.That(direct.StatusCode).IsEqualTo(HttpStatusCode.BadRequest).Because("a member isn't the group");

        var html = await PageAsync(member.Handle, member.Password!);
        await Assert.That(html).Contains("your roles don&#39;t allow it").And.Contains("the keys that control your account");

        // The role goes while the page is open.
        await SetRolesAsync(http, group, member, "member");
        var answer = await app.ApproveAsync(uri, OAuthTestClient.Ticket(html));
        await Assert.That(answer.GetProperty("scope").GetString()).IsEqualTo("atproto");
    }

    [Test]
    public async Task TheGroupsOwnPasswordStillGivesEverything()
    {
        using var http = Http();
        var (group, _) = await GroupAsync(http, []);
        using var app = NewApp(http);
        var answer = await app.SignInAsMemberAsync(group.Handle, group, "atproto repo:* identity:*");
        await Assert.That(answer.TryGetProperty("member", out _)).IsFalse();
        await Assert.That(answer.GetProperty("scope").GetString()).IsEqualTo("atproto repo:* identity:*");
    }

    [Test]
    public async Task SomeoneFromAnotherServerSignsInThere()
    {
        using var http = Http();
        using var home = Http(People);
        var (group, _) = await GroupAsync(http, []);
        var (person, other) = (await PersonAsync(home, "people"), await PersonAsync(home, "people"));
        await SetRolesAsync(http, group, person, "member", "admin");
        HandleFactory.Handles[person.Handle] = person.Did;

        using var app = NewApp(http);
        // Returns the page after the round trip. The person may sign in as someone else, or come back in another browser.
        async Task<(string Uri, HttpResponseMessage Page)> RoundTripAsync(AccountInfo signsIn, bool sameBrowser = true, string decision = "approve", string? named = null)
        {
            app.Verifier = OAuthTestClient.NewId();
            var uri = (await app.PushAsync("atproto repo:*", hint: group.Handle)).Body.GetProperty("request_uri").GetString()!;
            using var sent = await app.PostPageAsync("/oauth/authorize/member", ("request_uri", uri), ("identifier", named ?? person.Handle));
            var page = await sent.Content.ReadAsStringAsync();
            await Assert.That(page).Contains("Sign in at people.example");
            var cookie = sent.Headers.GetValues("Set-Cookie").Single();
            await Assert.That(cookie).Contains("httponly").And.Contains("secure").And.Contains("samesite=lax");

            var link = new Uri(WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(page, "href=\"([^\"]+)\"").Groups[1].Value));
            using var consent = await home.GetAsync(link.PathAndQuery);
            await Assert.That(await consent.Content.ReadAsStringAsync()).Contains("groups.example wants to use your account").And.Contains("Know which account is yours");
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(link.Query);
            using var decided = await home.PostAsync("/oauth/authorize/consent", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = query["client_id"]!, ["request_uri"] = query["request_uri"]!, ["identifier"] = signsIn.Handle, ["password"] = signsIn.Password!, ["decision"] = decision
            }));
            if (decided.StatusCode != HttpStatusCode.SeeOther)
                return (uri, new HttpResponseMessage(decided.StatusCode));

            using var back = new HttpRequestMessage(HttpMethod.Get, decided.Headers.Location!.PathAndQuery);
            if (sameBrowser)
                back.Headers.Add("Cookie", cookie.Split(';')[0]);
            return (uri, await http.SendAsync(back));
        }

        var (request, page) = await RoundTripAsync(person);
        var html = await page.Content.ReadAsStringAsync();
        await Assert.That(page.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(html);
        var answer = await app.ApproveAsync(request, OAuthTestClient.Ticket(html));
        await Assert.That(answer.GetProperty("member").GetString()).IsEqualTo(person.Did);
        await OkAsync(await app.CallAsync("com.atproto.repo.createRecord", Post(group)));

        // Nothing of theirs is kept.
        using (var scope = People.Value.Services.CreateScope())
            await Assert.That(scope.ServiceProvider.GetRequiredService<BlueNilePds.Pds.AccountManager.Db.AccountManagerDb>().Tokens.Any(token => token.Did == person.Did)).IsFalse();

        var (_, foreign) = await RoundTripAsync(person, sameBrowser: false);
        await Assert.That(await foreign.Content.ReadAsStringAsync()).Contains("another browser").And.DoesNotContain("ticket");
        var (_, cancelled) = await RoundTripAsync(person, decision: "deny");
        await Assert.That(await cancelled.Content.ReadAsStringAsync()).Contains("The sign-in was cancelled.");
        var (_, switched) = await RoundTripAsync(other);
        await Assert.That(switched.StatusCode).IsEqualTo(HttpStatusCode.BadRequest).Because("that server holds them to the account they named");
        var (_, outsider) = await RoundTripAsync(other, named: other.Did);
        await Assert.That(await outsider.Content.ReadAsStringAsync()).Contains("a member of @" + group.Handle).And.DoesNotContain("ticket");

        // A group may belong to a group, but someone who only belongs to the one can't come in as it.
        var (theirs, insider) = await GroupAsync(home, "people", [], []);
        await SetRolesAsync(http, group, theirs, "member", "admin");
        app.Verifier = OAuthTestClient.NewId();
        var pushed = (await app.PushAsync("atproto repo:*", hint: group.Handle)).Body.GetProperty("request_uri").GetString()!;
        using var away = await app.PostPageAsync("/oauth/authorize/member", ("request_uri", pushed), ("identifier", theirs.Did));
        var there = new Uri(WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Match(await away.Content.ReadAsStringAsync(), "href=\"([^\"]+)\"").Groups[1].Value));
        var asked = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(there.Query);
        var form = new Dictionary<string, string> { ["client_id"] = asked["client_id"]!, ["request_uri"] = asked["request_uri"]!, ["identifier"] = insider.Handle, ["password"] = insider.Password! };
        using var offered = await home.PostAsync("/oauth/authorize/member", new FormUrlEncodedContent(form));
        form["ticket"] = OAuthTestClient.Ticket(await offered.Content.ReadAsStringAsync());
        form["decision"] = "approve";
        using var agreed = await home.PostAsync("/oauth/authorize/consent", new FormUrlEncodedContent(form));
        using var returning = new HttpRequestMessage(HttpMethod.Get, agreed.Headers.Location!.PathAndQuery);
        returning.Headers.Add("Cookie", away.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        using var refused = await http.SendAsync(returning);
        await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("That account is a group.").And.DoesNotContain("ticket");
    }

    private static object Post(AccountInfo group) => new
    {
        repo = group.Did, collection = "com.example.post", record = new Dictionary<string, object> { ["$type"] = "com.example.post", ["text"] = "hello" }
    };

    private static object Membership(params string[] roles) => new { roles, createdAt = CreatedAt };

    private static object Typed(string collection, object record)
    {
        var value = JsonSerializer.SerializeToNode(record)!.AsObject();
        value["$type"] = collection;
        return value;
    }

    private static object Write(string collection, string rkey, object record) =>
        new Dictionary<string, object> { ["$type"] = "com.atproto.space.applyWrites#update", ["collection"] = collection, ["rkey"] = rkey, ["value"] = Typed(collection, record) };

    private static Task<HttpResponseMessage> SetAsync(OAuthTestClient app, AccountInfo group, string collection, string rkey, object record) =>
        app.CallAsync("com.atproto.space.putRecord", new { space = Members(group), repo = group.Did, collection, rkey, record = Typed(collection, record) });

    private static Task<HttpResponseMessage> DeleteAsync(OAuthTestClient app, AccountInfo group, string collection, string rkey) =>
        app.CallAsync("com.atproto.space.deleteRecord", new { space = Members(group), repo = group.Did, collection, rkey });

    private static async Task OkAsync(HttpResponseMessage response)
    {
        using (response)
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await response.Content.ReadAsStringAsync());
    }

    private static async Task RefusedAsync(HttpResponseMessage response, string error)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            await Assert.That(text).Contains($"\"error\":\"{error}\"");
        }
    }
}

/// <summary>Resolves the handles of accounts on the other test servers.</summary>
internal sealed class HandleFactory(IReadOnlyDictionary<string, string?> config) : TestWebAppFactory(config)
{
    public static System.Collections.Concurrent.ConcurrentDictionary<string, string> Handles { get; } = new();
    /// <summary>DIDs that can't be resolved at the moment.</summary>
    public static System.Collections.Concurrent.ConcurrentDictionary<string, bool> Down { get; } = new();

    protected override HttpClient CreateExternalHttpClient() => new(new Resolver(base.CreateExternalHttpClient())) { Timeout = TimeSpan.FromSeconds(5) };

    private sealed class Resolver(HttpClient rest) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/xrpc/com.atproto.identity.resolveHandle" &&
                Handles.TryGetValue(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query)["handle"].ToString(), out var did))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"did":"{{did}}"}""") };
            if (Down.ContainsKey(request.RequestUri.AbsolutePath.Trim('/')))
                throw new HttpRequestException("The directory is down.");
            using var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
            return await rest.SendAsync(copy, cancellationToken);
        }
    }
}
