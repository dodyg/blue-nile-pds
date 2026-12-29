using System.Net.Http.Json;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.Extensions.DependencyInjection;
using static BlueNilePds.Host.Tests.GroupSpaceTests;

namespace BlueNilePds.Host.Tests;

public class GroupMembershipTests
{
    private const string Join = "org.atgrp.requestJoin";
    private const string Cancel = "org.atgrp.cancelJoinRequest";
    private const string Leave = "org.atgrp.leaveGroup";
    private const string Host = "did:web:localhost";

    [Test]
    public async Task AnOpenGroupAdmitsWithItsDefaultRoles()
    {
        using var client = Factory.CreateClient();
        var group = await GroupAsync(client, "open");
        await PutAsync(client, group, GroupRecords.Role, "newcomer", new { @default = true });
        var person = await AccountHelper.CreateAccountAsync(client);

        var (error, joined) = await CallAsync(client, person, Join, new { group = group.Did });
        await Assert.That(error).IsNull();
        await Assert.That(joined.GetProperty("status").GetString()).IsEqualTo("admitted");
        var uri = joined.GetProperty("membership").GetProperty("uri").GetString();
        await Assert.That(uri).IsEqualTo($"{Members(group)}/{group.Did}/{GroupRecords.Membership}/{person.Did}");
        await Assert.That(await RolesAsync(group)).IsEquivalentTo(new[] { "member", "newcomer" });

        var again = (await CallAsync(client, person, Join, new { group = group.Did })).Body;
        await Assert.That(again.GetProperty("membership").GetProperty("cid").GetString()).IsEqualTo(joined.GetProperty("membership").GetProperty("cid").GetString());
    }

    [Test]
    public async Task ARequestWaitsUntilItIsApprovedDeniedOrWithdrawn()
    {
        using var client = Factory.CreateClient();
        var group = await GroupAsync(client, "approval");
        var (first, second, third) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        foreach (var person in new[] { first, second, third })
        {
            var asked = (await CallAsync(client, person, Join, new { group = group.Did, message = "Hello" })).Body;
            await Assert.That(asked.GetProperty("status").GetString()).IsEqualTo("pending");
            await Assert.That(asked.GetProperty("request").GetProperty("message").GetString()).IsEqualTo("Hello");
        }
        var repeated = (await CallAsync(client, first, Join, new { group = group.Did, message = "Again" })).Body;
        await Assert.That(repeated.GetProperty("request").GetProperty("message").GetString()).IsEqualTo("Hello");

        await Assert.That(await RequestsAsync(client, group)).IsEquivalentTo(new[] { first.Did, second.Did, third.Did });
        await Assert.That(await RequestsAsync(client, group, 1)).IsEquivalentTo(new[] { first.Did, second.Did, third.Did });

        await SetRolesAsync(client, group, first, "member");
        await Assert.That(await RequestsAsync(client, group)).IsEquivalentTo(new[] { second.Did, third.Did });
        using (var denied = await SendAsync(client, group.AccessJwt, "org.atgrp.denyJoinRequest", JsonContent.Create(new { member = second.Did })))
            denied.EnsureSuccessStatusCode();
        await Assert.That((await CallAsync(client, third, Cancel, new { group = group.Did })).Error).IsNull();
        await Assert.That(await RequestsAsync(client, group)).IsEmpty();
        await Assert.That((await CallAsync(client, third, Cancel, new { group = group.Did })).Error).IsEqualTo("JoinRequestNotFound");
        await Assert.That((await CallAsync(client, second, Join, new { group = group.Did })).Body.GetProperty("status").GetString()).IsEqualTo("pending");
    }

    [Test]
    public async Task AnInviteAdmitsOnceAndOnlyThePersonItNames()
    {
        using var client = Factory.CreateClient();
        var group = await GroupAsync(client, "invite");
        var (invited, other) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        var invite = await InviteAsync(client, group, invited);

        await Assert.That((await CallAsync(client, other, Join, new { group = group.Did })).Error).IsEqualTo("JoinClosed");
        await Assert.That((await CallAsync(client, other, Join, new { group = group.Did, invite })).Error).IsEqualTo("InvalidInvite");
        await Assert.That((await CallAsync(client, invited, Join, new { group = group.Did, invite })).Body.GetProperty("status").GetString()).IsEqualTo("admitted");

        await OkAsync(client, group, "deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = invited.Did });
        await Assert.That((await CallAsync(client, invited, Join, new { group = group.Did, invite })).Error).IsEqualTo("InvalidInvite");
        await Assert.That((await CallAsync(client, invited, Join, new { group = group.Did })).Error).IsEqualTo("JoinClosed");
    }

    [Test]
    public async Task ARevokedOrExpiredInviteAdmitsNobody()
    {
        using var client = Factory.CreateClient();
        var group = await GroupAsync(client, "invite");
        var (late, revoked, direct) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        await InviteAsync(client, group, late, DateTimeOffset.UtcNow.AddMinutes(-1));
        await Assert.That((await CallAsync(client, late, Join, new { group = group.Did })).Error).IsEqualTo("JoinClosed");

        var invite = await InviteAsync(client, group, revoked);
        await OkAsync(client, group, "deleteRecord", new { space = Inbox(revoked), repo = group.Did, collection = GroupRecords.Invite, rkey = invite.Split('/')[^1] });
        await Assert.That((await CallAsync(client, revoked, Join, new { group = group.Did })).Error).IsEqualTo("JoinClosed");

        await InviteAsync(client, group, direct, DateTimeOffset.UtcNow.AddDays(1));
        await SetRolesAsync(client, group, direct, "member");
        await Assert.That((await CallAsync(client, direct, Leave, new { group = group.Did })).Error).IsNull();
        await Assert.That((await CallAsync(client, direct, Join, new { group = group.Did })).Error).IsEqualTo("JoinClosed");
    }

    [Test]
    public async Task LeavingEndsAccessButNotForTheLastAdmin()
    {
        using var client = Factory.CreateClient();
        var group = await GroupAsync(client, "approval");
        var (admin, writer) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        await SetRolesAsync(client, group, admin, "member", "admin");
        await SetRolesAsync(client, group, writer, "member", "writer");
        var space = await CreateSpaceAsync(client, group, "com.example.forum", Policy([Grant("writer", read: true, write: true)]));
        await Assert.That(await NotifyAsync(client, writer, space)).IsTrue();

        await Assert.That((await CallAsync(client, writer, Leave, new { group = group.Did })).Error).IsNull();
        await Assert.That(await IsWriterAsync(group, writer, space)).IsFalse();
        await Assert.That((await CallAsync(client, writer, Leave, new { group = group.Did })).Error).IsEqualTo("NotAMember");
        await Assert.That((await CallAsync(client, admin, Leave, new { group = group.Did })).Error).IsEqualTo("LastAdmin");
    }

    [Test]
    public async Task OnlyATokenMadeForThisCallIsAccepted()
    {
        using var client = Factory.CreateClient();
        var group = await GroupAsync(client, "open");
        var person = await AccountHelper.CreateAccountAsync(client);
        var body = new { group = group.Did };

        await Assert.That((await CallAsync(client, person, Join, body, audience: "did:web:elsewhere.example")).Error).IsEqualTo("BadJwtAudience");
        await Assert.That((await CallAsync(client, person, Join, body, audience: Host + "#other")).Error).IsEqualTo("BadJwtAudience");
        await Assert.That((await CallAsync(client, person, Join, body, method: Leave)).Error).IsEqualTo("BadJwtLexiconMethod");
        await Assert.That(await PostErrorAsync(client, person.AccessJwt, Join, body)).IsNotNull();
        await Assert.That(await PostErrorAsync(client, null, Join, body)).IsEqualTo("BadJwt");
        var token = Token(person, Host, Join);
        await Assert.That(await PostErrorAsync(client, token[..^4] + "AAAA", Join, body)).IsEqualTo("InvalidToken");
        await Assert.That(await RolesAsync(group)).IsEmpty();
        await Assert.That((await CallAsync(client, person, Join, body, audience: Host)).Error).IsNull();
        await Assert.That((await CallAsync(client, person, Join, new { group = person.Did })).Error).IsEqualTo("GroupNotFound");
    }

    [Test]
    public async Task AnAccountHereCanNameThisHostsServiceInstead()
    {
        using var client = Factory.CreateClient();
        var group = await GroupAsync(client, "open");
        var person = await AccountHelper.CreateAccountAsync(client);
        await Assert.That(await PostErrorAsync(client, person.AccessJwt, Join, new { group = group.Did }, Host + "#atgrp")).IsNull();
        await Assert.That(await RolesAsync(group)).IsEquivalentTo(new[] { "member" });
        await Assert.That(await PostErrorAsync(client, person.AccessJwt, Leave, new { group = group.Did }, "did:web:elsewhere.invalid#atgrp")).IsNotNull();
        await Assert.That(await RolesAsync(group)).IsEquivalentTo(new[] { "member" });
    }

    [Test]
    public async Task AnInviteToAMemberDoesNotSurviveTheirRemoval()
    {
        using var client = Factory.CreateClient();
        var group = await GroupAsync(client, "invite");
        var person = await AccountHelper.CreateAccountAsync(client);
        await SetRolesAsync(client, group, person, "member");
        await InviteAsync(client, group, person);
        await OkAsync(client, group, "deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = person.Did });
        await Assert.That((await CallAsync(client, person, Join, new { group = group.Did })).Error).IsEqualTo("JoinClosed");

        // One written afterwards is a new decision.
        await InviteAsync(client, group, person);
        await Assert.That((await CallAsync(client, person, Join, new { group = group.Did })).Error).IsNull();
    }

    [Test]
    public async Task TheHostPublishesItsServices()
    {
        using var client = Factory.CreateClient();
        var document = await client.GetFromJsonAsync<JsonElement>("/.well-known/did.json");
        await Assert.That(document.GetProperty("id").GetString()).IsEqualTo(Host);
        await Assert.That(document.GetProperty("service").EnumerateArray().Select(service => service.GetProperty("id").GetString()))
            .IsEquivalentTo(new[] { "#atproto_pds", "#atgrp" });
    }

    private static async Task<AccountInfo> GroupAsync(HttpClient client, string joinPolicy)
    {
        var group = await CreateGroupAsync(client);
        await OkAsync(client, group, "putRecord", new
        {
            space = $"at:space/{group.Did}/{GroupRecords.MetaSpace}/self", repo = group.Did, collection = GroupRecords.Config, rkey = "self",
            record = new Dictionary<string, object> { ["$type"] = GroupRecords.Config, ["joinPolicy"] = joinPolicy }
        });
        return group;
    }

    private static string Inbox(AccountInfo person) => $"at:space/{person.Did}/{GroupRecords.InboxSpace}/self";

    private static async Task<string> InviteAsync(HttpClient client, AccountInfo group, AccountInfo person, DateTimeOffset? expires = null)
    {
        var record = new Dictionary<string, object> { ["$type"] = GroupRecords.Invite, ["createdAt"] = CreatedAt };
        if (expires is { } time)
            record["expiresAt"] = time.UtcDateTime.ToString("O");
        var rkey = TID.NextStr();
        await OkAsync(client, group, "createRecord", new { space = Inbox(person), repo = group.Did, collection = GroupRecords.Invite, rkey, record });
        return $"{Inbox(person)}/{group.Did}/{GroupRecords.Invite}/{rkey}";
    }

    private static async Task<IEnumerable<string>> RolesAsync(AccountInfo group) =>
        (await RecordsAsync(group, Members(group), GroupRecords.Membership)).SelectMany(record => record.GetProperty("roles").EnumerateArray())
            .Select(role => role.GetString()!).ToArray();

    private static async Task<List<string>> RequestsAsync(HttpClient client, AccountInfo group, int limit = 50)
    {
        var members = new List<string>();
        string? cursor = null;
        do
        {
            using var response = await SendAsync(client, group.AccessJwt, $"org.atgrp.listJoinRequests?limit={limit}&cursor=".Replace("&cursor=",
                cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor), StringComparison.Ordinal));
            response.EnsureSuccessStatusCode();
            var page = await AuthTestHelper.ReadJsonAsync(response);
            members.AddRange(page.GetProperty("requests").EnumerateArray().Select(request => request.GetProperty("member").GetString()!));
            cursor = page.TryGetProperty("cursor", out var next) ? next.GetString() : null;
        }
        while (cursor is not null);
        return members;
    }

    private static string Token(AccountInfo person, string audience, string method)
    {
        using var scope = Factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ServiceJwtBuilder>().CreateServiceJwt(person.Did, audience, method);
    }

    private static async Task<(string? Error, JsonElement Body)> CallAsync(HttpClient client, AccountInfo person, string nsid, object body,
        string audience = Host + "#atgrp", string? method = null)
    {
        using var response = await SendAsync(client, Token(person, audience, method ?? nsid), nsid, JsonContent.Create(body));
        if (response.Content.Headers.ContentLength is 0)
            return (null, default);
        var result = await AuthTestHelper.ReadJsonAsync(response);
        if (response.IsSuccessStatusCode)
            return (null, result);
        return (result.GetProperty("error").GetString(), result);
    }

    private static async Task<string?> PostErrorAsync(HttpClient client, string? token, string nsid, object body, string? proxy = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/" + nsid) { Content = JsonContent.Create(body) };
        if (token is not null)
            request.Headers.Authorization = new("Bearer", token);
        if (proxy is not null)
            request.Headers.Add("atproto-proxy", proxy);
        using var response = await client.SendAsync(request);
        if (response.IsSuccessStatusCode)
            return null;
        return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("error").GetString();
    }
}
