using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.Extensions.DependencyInjection;

namespace BlueNilePds.Host.Tests;

public class GroupSpaceTests
{
    private const string PostSpace = "com.example.forum";
    private const string TargetHost = "group-target.example.test";
    internal const string CreatedAt = "2026-12-27T00:00:00.000Z";

    internal static readonly TestWebAppFactory Factory = new(new Dictionary<string, string?>
    {
        ["Config:PDS_GROUPS_ENABLED"] = "true"
    });

    [Test]
    public async Task RolesDecideWhoReadsAndWrites()
    {
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        var member = await AccountHelper.CreateAccountAsync(client);
        var space = await CreateSpaceAsync(client, group, PostSpace, Policy([Grant("member", read: true), Grant("writer", write: true)]));

        await Assert.That(await AuthorizeAsync(client, member, space)).IsEqualTo("SpaceNotFound");
        await Assert.That(await NotifyAsync(client, member, space)).IsFalse();

        await SetRolesAsync(client, group, member, "member");
        await Assert.That(await AuthorizeAsync(client, member, space)).IsNull();
        await Assert.That(await NotifyAsync(client, member, space)).IsFalse();

        await SetRolesAsync(client, group, member, "member", "writer");
        await Assert.That(await NotifyAsync(client, member, space)).IsTrue();
        await Assert.That(await IsWriterAsync(group, member, space)).IsTrue();

        await SetRolesAsync(client, group, member, "writer");
        await Assert.That(await AuthorizeAsync(client, member, space)).IsEqualTo("SpaceNotFound");
        await Assert.That(await IsWriterAsync(group, member, space)).IsTrue();

        await SetRolesAsync(client, group, member, "unknown-role");
        await Assert.That(await IsWriterAsync(group, member, space)).IsFalse();
        await Assert.That(await NotifyAsync(client, member, space)).IsFalse();
    }

    [Test]
    public async Task LosingWriteByAnyRouteRemovesTheWriter()
    {
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        var (leaving, roleless, ungranted, kept) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client),
            await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        await PutAsync(client, group, GroupRecords.Role, "poster", new { displayName = "Poster" });
        await PutAsync(client, group, GroupRecords.Role, "guest", new { });
        var space = await CreateSpaceAsync(client, group, PostSpace,
            Policy([Grant("writer", write: true), Grant("poster", write: true), Grant("guest", write: true)]));
        await SetRolesAsync(client, group, leaving, "writer");
        await SetRolesAsync(client, group, roleless, "poster");
        await SetRolesAsync(client, group, ungranted, "guest");
        await SetRolesAsync(client, group, kept, "writer", "guest", "poster");
        foreach (var writer in new[] { leaving, roleless, ungranted, kept })
            await Assert.That(await NotifyAsync(client, writer, space)).IsTrue();

        await OkAsync(client, group, "deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = leaving.Did });
        await Assert.That(await IsWriterAsync(group, leaving, space)).IsFalse();
        await Assert.That(await IsWriterAsync(group, roleless, space)).IsTrue();

        await OkAsync(client, group, "deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Role, rkey = "poster" });
        await Assert.That(await IsWriterAsync(group, roleless, space)).IsFalse();
        await Assert.That(await IsWriterAsync(group, ungranted, space)).IsTrue();

        await OkAsync(client, group, "updateSpace", new { space, policy = Policy([Grant("writer", write: true)]) });
        await Assert.That(await IsWriterAsync(group, ungranted, space)).IsFalse();
        await Assert.That(await IsWriterAsync(group, kept, space)).IsTrue();
    }

    private static Dictionary<string, object> OpenTo(bool write) => new() { ["$type"] = AuthorityPolicy.Member, ["publicWrite"] = write };

    [Test]
    public async Task WritersOfAMemberSpaceFollowItsPolicyAndKeepTheirPlace()
    {
        using var client = Factory.CreateClient();
        var owner = await AccountHelper.CreateAccountAsync(client);
        var (visitor, member) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        var space = await CreateSpaceAsync(client, owner, PostSpace, OpenTo(write: true));
        await MemberAsync(client, owner, "putMembers", new { space, members = new[] { new { did = member.Did, read = true, write = true } } });
        foreach (var writer in new[] { visitor, member })
            await Assert.That(await NotifyAsync(client, writer, space)).IsTrue();

        await OkAsync(client, owner, "updateSpace", new { space, policy = OpenTo(write: false) });
        await Assert.That(await IsWriterAsync(owner, visitor, space)).IsFalse();
        await Assert.That(await IsWriterAsync(owner, member, space)).IsTrue();
        var written = TID.NextStr();
        await Assert.That(await NotifyAsync(client, visitor, space, written)).IsFalse();

        await OkAsync(client, owner, "updateSpace", new { space, policy = OpenTo(write: true) });
        await Assert.That(await IsWriterAsync(owner, visitor, space)).IsTrue();
        await Assert.That((await WriterAsync(owner, visitor, space))!.RepoRev).IsEqualTo(written);
    }

    [Test]
    public async Task SomeoneUnblockedIsListedWhereTheirRepoIs()
    {
        using var client = Factory.CreateClient();
        var (owner, writer) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        var space = await CreateSpaceAsync(client, owner, PostSpace, OpenTo(write: true));
        await Assert.That(await NotifyAsync(client, writer, space)).IsTrue();
        await MemberAsync(client, owner, "putMembers", new { space, members = new[] { new { did = writer.Did, read = true, write = false } } });
        var written = TID.NextStr();
        await Assert.That(await NotifyAsync(client, writer, space, written)).IsFalse();
        await Assert.That(await IsWriterAsync(owner, writer, space)).IsFalse();

        await MemberAsync(client, owner, "removeMembers", new { space, dids = new[] { writer.Did } });
        await Assert.That(await IsWriterAsync(owner, writer, space)).IsTrue();
        await Assert.That((await WriterAsync(owner, writer, space))!.RepoRev).IsEqualTo(written);
    }

    private static async Task MemberAsync(HttpClient client, AccountInfo owner, string method, object body)
    {
        using var response = await SendAsync(client, owner.AccessJwt, "com.atproto.memberspace." + method, JsonContent.Create(body));
        response.EnsureSuccessStatusCode();
    }

    [Test]
    public async Task AWebDidWithAPortIsFoundByItsRecordKey()
    {
        foreach (var did in new[] { "did:web:example.com%3A8443", "did:web:example.com%3A8443:users:ann", "did:web:example.com", "did:web:example.com:users:ann", "did:plc:abcdefghijklmnopqrstuvwx" })
            await Assert.That(GroupRecords.MemberDid(GroupRecords.MemberKey(did))).IsEqualTo(did);
        // A number may be a path as well.
        await Assert.That(GroupRecords.MemberDids("did:web:example.com:8443")).IsEquivalentTo(new[] { "did:web:example.com%3A8443", "did:web:example.com:8443" });

        const string writer = "did:web:example.com%3A8443";
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        var space = await CreateSpaceAsync(client, group, PostSpace, Policy([Grant("member", read: true, write: true)]));
        await PutAsync(client, group, GroupRecords.Membership, GroupRecords.MemberKey(writer), new { roles = new[] { "member" }, createdAt = CreatedAt });
        SpaceReference.TryParse(space, out var reference);
        async Task<bool> IsListedAsync()
        {
            using var scope = Factory.Services.CreateScope();
            await using var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(group.Did);
            return (await actor.SpaceAuthority.ListWritersAsync(reference!, null, 100, default)).Any(row => row.Did == writer && !row.Removed);
        }

        using (var scope = Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SpaceFederationService>().AdmitAsync(reference!, writer, TID.NextStr(), new byte[32], default);
        await Assert.That(await IsListedAsync()).IsTrue();
        await OkAsync(client, group, "deleteRecord", new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = GroupRecords.MemberKey(writer) });
        await Assert.That(await IsListedAsync()).IsFalse();
    }

    [Test]
    [Arguments("""{"$type":"\ud800"}""")]
    [Arguments("""{"$type":"org.atgrp.policy","grants":[{"role":"\ud800"}]}""")]
    [Arguments("""{"$type":"org.atgrp.policy","grants":[{"role":"member","permissions":["\ud800"]}]}""")]
    [Arguments("""{"$type":"com.atproto.managedspace.policy","managingApp":"\ud800"}""")]
    public async Task APolicyWithBrokenTextIsRefused(string policy)
    {
        using var client = Factory.CreateClient();
        var owner = await AccountHelper.CreateAccountAsync(client);
        using var response = await SendAsync(client, owner.AccessJwt, "com.atproto.space.createSpace",
            new StringContent($$"""{"spaceType":"{{PostSpace}}","skey":"self","policy":{{policy}}}""", System.Text.Encoding.UTF8, "application/json"));
        await Assert.That(response.StatusCode).IsEqualTo(System.Net.HttpStatusCode.BadRequest);
        await Assert.That((await AuthTestHelper.ReadJsonAsync(response)).GetProperty("error").GetString()).IsEqualTo("InvalidRequest");
    }

    [Test]
    public async Task ThePolicyIsPublishedAndAPublicSpaceNeedsNoMembership()
    {
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        var outsider = await AccountHelper.CreateAccountAsync(client);
        var space = await CreateSpaceAsync(client, group, PostSpace, Policy([Grant("writer", read: true, write: true)], publicRead: true));

        await Assert.That(await AuthorizeAsync(client, null, space)).IsNull();
        await Assert.That(await AuthorizeAsync(client, outsider, space)).IsNull();
        await Assert.That(await NotifyAsync(client, outsider, space)).IsFalse();

        var published = (await RecordsAsync(group, space, SpaceWriterRepository.PolicyCollection)).Single().GetProperty("policy");
        await Assert.That(published.GetProperty("$type").GetString()).IsEqualTo(AuthorityPolicy.Group);
        await Assert.That(published.GetProperty("publicRead").GetBoolean()).IsTrue();
        await Assert.That(published.GetProperty("grants")[0].GetProperty("role").GetString()).IsEqualTo("writer");
    }

    [Test]
    public async Task TheHostKeepsTheSpaceIndex()
    {
        using var client = Factory.CreateClient();
        var group = await AccountHelper.CreateAccountAsync(client);
        var early = await CreateSpaceAsync(client, group, PostSpace, Policy([]), "early");
        await CreateGroupSpacesAsync(client, group);
        await Assert.That(await IndexAsync(group)).IsEquivalentTo(new[] { early });

        var late = await CreateSpaceAsync(client, group, PostSpace, Policy([]), "late");
        await CreateSpaceAsync(client, group, PostSpace, Policy([], unlisted: true), "hidden");
        await CreateSpaceAsync(client, group, PostSpace, new Dictionary<string, object> { ["$type"] = AuthorityPolicy.Member }, "plain");
        await Assert.That(await IndexAsync(group)).IsEquivalentTo(new[] { early, late });

        await OkAsync(client, group, "updateSpace", new { space = early, policy = Policy([], unlisted: true) });
        await Assert.That(await IndexAsync(group)).IsEquivalentTo(new[] { late });
        await OkAsync(client, group, "deleteSpace", new { space = late });
        await Assert.That(await IndexAsync(group)).IsEmpty();
        await OkAsync(client, group, "updateSpace", new { space = early, policy = Policy([]) });
        await Assert.That(await IndexAsync(group)).IsEquivalentTo(new[] { early });

        await Assert.That(await PutErrorAsync(client, group, GroupRecords.Index, TID.NextStr(), new { space = late, createdAt = CreatedAt }))
            .IsEqualTo("InvalidRequest");
    }

    [Test]
    public async Task TheGroupsOwnSpacesCannotBeRemoved()
    {
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        foreach (var type in new[] { GroupRecords.MetaSpace, GroupRecords.MembersSpace })
        {
            var space = $"at:space/{group.Did}/{type}/self";
            await Assert.That(await ErrorAsync(client, group, "deleteSpace", new { space })).IsEqualTo("InvalidRequest");
            await Assert.That(await ErrorAsync(client, group, "clearRecords", new { space, repo = group.Did })).IsEqualTo("InvalidRequest");
            await Assert.That(await ErrorAsync(client, group, "updateSpace",
                new { space, policy = new Dictionary<string, object> { ["$type"] = AuthorityPolicy.Personal } })).IsEqualTo("InvalidRequest");
        }
    }

    [Test]
    public async Task AGroupKeepsItsLastAdmin()
    {
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        var (first, second) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        await SetRolesAsync(client, group, first, "admin");
        var remove = new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = first.Did };

        await Assert.That(await ErrorAsync(client, group, "deleteRecord", remove)).IsEqualTo("LastAdmin");
        await Assert.That(await PutErrorAsync(client, group, GroupRecords.Membership, first.Did, new { roles = new[] { "member" }, createdAt = CreatedAt }))
            .IsEqualTo("LastAdmin");
        await Assert.That(await PutErrorAsync(client, group, GroupRecords.Role, "admin", new { canAssign = new[] { "member" } })).IsEqualTo("LastAdmin");
        await Assert.That((await RecordsAsync(group, Members(group), GroupRecords.Membership)).Single().GetProperty("roles")[0].GetString()).IsEqualTo("admin");

        await SetRolesAsync(client, group, second, "admin");
        await OkAsync(client, group, "deleteRecord", remove);
    }

    [Test]
    public async Task InvalidGroupRecordsAndPoliciesAreRefused()
    {
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        foreach (var key in new[] { "ab", "a-3f9", "Admin" })
            await Assert.That(await PutErrorAsync(client, group, GroupRecords.Role, key, new { })).IsEqualTo("InvalidRequest");
        await Assert.That(await PutErrorAsync(client, group, GroupRecords.Role, "editor", new { canAssign = "*" })).IsEqualTo("InvalidRequest");
        await Assert.That(await PutErrorAsync(client, group, GroupRecords.Membership, "someone", new { roles = new[] { "member" }, createdAt = CreatedAt }))
            .IsEqualTo("InvalidRequest");
        await Assert.That(await PutErrorAsync(client, group, GroupRecords.Membership, group.Did, new { roles = new[] { "member" } })).IsEqualTo("InvalidRequest");

        foreach (var grants in new object[] { new[] { Grant("member"), Grant("member") }, new[] { Grant("a1") }, "member" })
        {
            var policy = new Dictionary<string, object> { ["$type"] = AuthorityPolicy.Group, ["grants"] = grants };
            await Assert.That(await ErrorAsync(client, group, "createSpace", new { spaceType = PostSpace, policy })).IsEqualTo("InvalidRequest");
        }
    }

    [Test]
    public async Task AnExistingSpaceBecomesAGroupSpaceInPlace()
    {
        using var client = Factory.CreateClient();
        var group = await AccountHelper.CreateAccountAsync(client);
        var member = await AccountHelper.CreateAccountAsync(client);
        var open = new Dictionary<string, object> { ["$type"] = AuthorityPolicy.Member, ["publicWrite"] = true };
        await CreateSpaceAsync(client, group, GroupRecords.MembersSpace, open);
        var space = await CreateSpaceAsync(client, group, PostSpace, open);
        await PutAsync(client, group, GroupRecords.Role, "writer", new { });
        await PutAsync(client, group, GroupRecords.Membership, member.Did, new { roles = new[] { "writer" }, createdAt = CreatedAt });
        var stranger = await AccountHelper.CreateAccountAsync(client);
        await Assert.That(await NotifyAsync(client, member, space)).IsTrue();
        await Assert.That(await NotifyAsync(client, stranger, space)).IsTrue();

        await OkAsync(client, group, "updateSpace", new { space, policy = Policy([Grant("writer", read: true, write: true)]) });
        await OkAsync(client, group, "updateSpace", new { space = Members(group), policy = Policy([Grant("writer", read: true, write: true)]) });
        await Assert.That(await IsWriterAsync(group, member, space)).IsTrue();
        await Assert.That(await IsWriterAsync(group, stranger, space)).IsFalse();
        await Assert.That(await AuthorizeAsync(client, member, space)).IsNull();
        await Assert.That(await IndexAsync(group)).IsEquivalentTo(new[] { space });
    }

    [Test]
    public async Task GroupsStayOffUntilTheOperatorEnablesThem()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        await Assert.That(await ErrorAsync(client, account, "createSpace", new { spaceType = PostSpace, policy = Policy([]) })).IsEqualTo("UnsupportedPolicy");
    }

    [Test]
    public async Task AGroupMovesToAnotherHostWithItsRolesInForce()
    {
        await using var target = Target();
        using var client = Factory.CreateClient();
        using var moved = target.CreateClient();
        var group = await CreateGroupAsync(client);
        var (member, former) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        var space = await CreateSpaceAsync(client, group, PostSpace, Policy([Grant("writer", read: true, write: true)]));
        await SetRolesAsync(client, group, member, "writer");
        await SetRolesAsync(client, group, former, "writer");
        await Assert.That(await NotifyAsync(client, member, space)).IsTrue();
        await Assert.That(await NotifyAsync(client, former, space)).IsTrue();

        var jwt = await MoveAccountAsync(client, moved, group);

        var metadata = await ExportAsync(client, group, "exportSpaceMeta", space);
        await SetRolesAsync(client, group, former, "member");
        await ImportAsync(moved, jwt, "importSpaceMeta", metadata);
        foreach (var own in new[] { $"at:space/{group.Did}/{GroupRecords.MetaSpace}/self", Members(group) })
        {
            await ImportAsync(moved, jwt, "importSpaceMeta", await ExportAsync(client, group, "exportSpaceMeta", own));
            await ImportAsync(moved, jwt, "importRepo", await ExportAsync(client, group, "getRepo", own));
        }

        await Assert.That(await IsWriterAsync(group, member, space, target)).IsTrue();
        await Assert.That(await IsWriterAsync(group, former, space, target)).IsFalse();
        await Assert.That((await RecordsAsync(group, Members(group), GroupRecords.Index, target)).Single().GetProperty("space").GetString()).IsEqualTo(space);
    }

    [Test]
    public async Task ASpaceImportedAfterTheMembersIsInTheIndex()
    {
        await using var target = Target();
        using var client = Factory.CreateClient();
        using var moved = target.CreateClient();
        var group = await CreateGroupAsync(client);
        var early = await CreateSpaceAsync(client, group, PostSpace, Policy([]), "early");
        var jwt = await MoveAccountAsync(client, moved, group);
        await ImportAsync(moved, jwt, "importSpaceMeta", await ExportAsync(client, group, "exportSpaceMeta", Members(group)));
        await ImportAsync(moved, jwt, "importRepo", await ExportAsync(client, group, "getRepo", Members(group)));
        await Assert.That(await IndexAsync(group, target)).IsEquivalentTo(new[] { early });

        var late = await CreateSpaceAsync(client, group, PostSpace, Policy([]), "late");
        await ImportAsync(moved, jwt, "importSpaceMeta", await ExportAsync(client, group, "exportSpaceMeta", late));
        await Assert.That(await IndexAsync(group, target)).IsEquivalentTo(new[] { early, late }).Because("a listed space may still be on its way");
        await OkAsync(client, group, "updateSpace", new { space = late, policy = Policy([], unlisted: true) });
        await ImportAsync(moved, jwt, "importSpaceMeta", await ExportAsync(client, group, "exportSpaceMeta", late));
        await Assert.That(await IndexAsync(group, target)).IsEquivalentTo(new[] { early });
    }

    [Test]
    public async Task AccessThatComesBackListsTheWriterWhereTheirRepoIs()
    {
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        var (writer, removed) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        await PutAsync(client, group, GroupRecords.Role, "poster", new { });
        var space = await CreateSpaceAsync(client, group, PostSpace, Policy([Grant("poster", write: true)]));
        foreach (var account in new[] { writer, removed })
        {
            await SetRolesAsync(client, group, account, "member", "poster");
            await Assert.That(await NotifyAsync(client, account, space)).IsTrue();
        }
        await OkAsync(client, group, "removeWriter", new { space, repo = removed.Did });

        var membership = new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = writer.Did };
        var role = new { space = Members(group), repo = group.Did, collection = GroupRecords.Role, rkey = "poster" };
        await ReturnsAsync(() => SetRolesAsync(client, group, writer, "member"), () => SetRolesAsync(client, group, writer, "member", "poster"));
        await ReturnsAsync(() => OkAsync(client, group, "deleteRecord", membership), () => SetRolesAsync(client, group, writer, "poster"));
        await ReturnsAsync(() => OkAsync(client, group, "deleteRecord", role), () => PutAsync(client, group, GroupRecords.Role, "poster", new { }));
        await ReturnsAsync(() => OkAsync(client, group, "updateSpace", new { space, policy = Policy([Grant("poster", read: true)]) }),
            () => OkAsync(client, group, "updateSpace", new { space, policy = Policy([Grant("poster", write: true)]) }));

        // Taken out on purpose, also while their role was gone, someone stays out until they write again.
        await SetRolesAsync(client, group, removed, "member");
        await SetRolesAsync(client, group, removed, "member", "poster");
        await Assert.That(await IsWriterAsync(group, removed, space)).IsFalse();
        await Assert.That(await NotifyAsync(client, removed, space)).IsTrue();
        await SetRolesAsync(client, group, removed, "member");
        await OkAsync(client, group, "removeWriter", new { space, repo = removed.Did });
        await SetRolesAsync(client, group, removed, "member", "poster");
        await Assert.That(await IsWriterAsync(group, removed, space)).IsFalse();

        async Task ReturnsAsync(Func<Task> lose, Func<Task> regain)
        {
            await lose();
            await Assert.That(await IsWriterAsync(group, writer, space)).IsFalse();
            var rev = TID.NextStr();
            await Assert.That(await NotifyAsync(client, writer, space, rev)).IsFalse();
            await regain();
            var row = await WriterAsync(group, writer, space);
            await Assert.That(row!.Removed).IsFalse();
            await Assert.That(row.RepoRev).IsEqualTo(rev);
        }
    }

    [Test]
    public async Task AMemberListedAgainWithWriteIsAWriterAgain()
    {
        using var client = Factory.CreateClient();
        var (owner, writer) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        var space = await CreateSpaceAsync(client, owner, PostSpace, new Dictionary<string, object> { ["$type"] = AuthorityPolicy.Member });
        async Task PutMemberAsync(bool write)
        {
            using var response = await SendAsync(client, owner.AccessJwt, "com.atproto.memberspace.putMembers",
                JsonContent.Create(new { space, members = new[] { new { did = writer.Did, read = true, write } } }));
            response.EnsureSuccessStatusCode();
        }

        await PutMemberAsync(true);
        await Assert.That(await NotifyAsync(client, writer, space)).IsTrue();
        await PutMemberAsync(false);
        var rev = TID.NextStr();
        await Assert.That(await NotifyAsync(client, writer, space, rev)).IsFalse();
        await Assert.That(await IsWriterAsync(owner, writer, space)).IsFalse();
        await PutMemberAsync(true);
        await Assert.That((await WriterAsync(owner, writer, space))!.RepoRev).IsEqualTo(rev);
        await Assert.That(await IsWriterAsync(owner, writer, space)).IsTrue();
    }

    [Test]
    public async Task SomeoneCanAlwaysChangeRolesAndMemberships()
    {
        using var client = Factory.CreateClient();
        var group = await CreateGroupAsync(client);
        var (admin, helper) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        var full = new { canAssign = new[] { "*" }, permissions = new[] { "include:org.atgrp.authManageAdmin" } };
        await PutAsync(client, group, GroupRecords.Role, "admin", full);
        await PutAsync(client, group, GroupRecords.Role, "helper", new { canAssign = new[] { "*" }, permissions = new[] { "include:org.atgrp.authManageMembers" } });
        await SetRolesAsync(client, group, admin, "admin");
        await SetRolesAsync(client, group, helper, "helper");

        foreach (var permissions in new[] { [], new[] { "include:org.atgrp.authManageMembers" } })
            await Assert.That(await PutErrorAsync(client, group, GroupRecords.Role, "admin", new { canAssign = new[] { "*" }, permissions })).IsEqualTo("LastAdmin");
        await Assert.That(await ErrorAsync(client, group, "deleteRecord",
            new { space = Members(group), repo = group.Did, collection = GroupRecords.Membership, rkey = admin.Did })).IsEqualTo("LastAdmin");

        // The members space's own policy can hold the power as well.
        const string manage = "space:org.atgrp.members?skey=self&collection=org.atgrp.role&collection=org.atgrp.membership&action=create&action=update&action=delete";
        await OkAsync(client, group, "updateSpace", new { space = Members(group), policy = Policy([Grant("member", read: true), new { role = "helper", permissions = new[] { manage } }]) });
        await PutAsync(client, group, GroupRecords.Role, "admin", new { });
        await Assert.That(await ErrorAsync(client, group, "updateSpace", new { space = Members(group), policy = Policy([Grant("member", read: true)]) })).IsEqualTo("LastAdmin");
    }

    private static TestWebAppFactory Target() => new(new Dictionary<string, string?>
    {
        ["Config:PDS_HOSTNAME"] = TargetHost, ["Config:PDS_JWT_SECRET"] = "abcdef0123456789abcdef0123456789",
        ["Config:PDS_ACCEPTING_SPACE_IMPORTS"] = "true", ["Config:PDS_GROUPS_ENABLED"] = "true"
    });

    private static async Task<string?> MoveAccountAsync(HttpClient client, HttpClient moved, AccountInfo group)
    {
        using var token = await SendAsync(client, group.AccessJwt, "com.atproto.server.getServiceAuth?aud=" +
            Uri.EscapeDataString("did:web:" + TargetHost) + "&lxm=com.atproto.server.createAccount");
        token.EnsureSuccessStatusCode();
        using var created = await SendAsync(moved, (await AuthTestHelper.ReadJsonAsync(token)).GetProperty("token").GetString(),
            "com.atproto.server.createAccount", JsonContent.Create(new { did = group.Did, handle = group.Handle, email = group.Email, password = group.Password }));
        created.EnsureSuccessStatusCode();
        return (await AuthTestHelper.ReadJsonAsync(created)).GetProperty("accessJwt").GetString();
    }

    internal static async Task<AccountInfo> CreateGroupAsync(HttpClient client)
    {
        var group = await AccountHelper.CreateAccountAsync(client);
        await CreateGroupSpacesAsync(client, group);
        await PutAsync(client, group, GroupRecords.Role, "admin", new { canAssign = new[] { "*" } });
        await PutAsync(client, group, GroupRecords.Role, "writer", new { });
        await PutAsync(client, group, GroupRecords.Role, "member", new { @default = true });
        return group;
    }

    private static async Task CreateGroupSpacesAsync(HttpClient client, AccountInfo group)
    {
        await CreateSpaceAsync(client, group, GroupRecords.MetaSpace, Policy([], publicRead: true));
        await CreateSpaceAsync(client, group, GroupRecords.MembersSpace, Policy([Grant("member", read: true, write: true)]));
    }

    internal static string Members(AccountInfo group) => $"at:space/{group.Did}/{GroupRecords.MembersSpace}/self";

    internal static object Grant(string role, bool read = false, bool write = false) => new { role, read, write };

    internal static Dictionary<string, object> Policy(object[] grants, bool publicRead = false, bool unlisted = false) =>
        new() { ["$type"] = AuthorityPolicy.Group, ["publicRead"] = publicRead, ["unlisted"] = unlisted, ["grants"] = grants };

    internal static async Task<string> CreateSpaceAsync(HttpClient client, AccountInfo group, string spaceType, object policy, string skey = "self")
    {
        await OkAsync(client, group, "createSpace", new { spaceType, skey, policy });
        return $"at:space/{group.Did}/{spaceType}/{skey}";
    }

    internal static Task SetRolesAsync(HttpClient client, AccountInfo group, AccountInfo member, params string[] roles) =>
        PutAsync(client, group, GroupRecords.Membership, member.Did, new { roles, createdAt = CreatedAt });

    internal static Task PutAsync(HttpClient client, AccountInfo group, string collection, string rkey, object record) =>
        OkAsync(client, group, "putRecord", new { space = Members(group), repo = group.Did, collection, rkey, record = Typed(collection, record) });

    internal static Task<string?> PutErrorAsync(HttpClient client, AccountInfo group, string collection, string rkey, object record) =>
        ErrorAsync(client, group, "putRecord", new { space = Members(group), repo = group.Did, collection, rkey, record = Typed(collection, record) });

    private static JsonObject Typed(string collection, object record)
    {
        var value = JsonSerializer.SerializeToNode(record)!.AsObject();
        value["$type"] = collection;
        return value;
    }

    /// <summary>Asks for a reading credential. Returns the error, or null when access was given.</summary>
    private static async Task<string?> AuthorizeAsync(HttpClient client, AccountInfo? reader, string space)
    {
        string? delegationToken = null;
        if (reader is not null)
        {
            using var delegation = await SendAsync(client, reader.AccessJwt, "com.atproto.space.getDelegationToken?space=" + Uri.EscapeDataString(space));
            delegation.EnsureSuccessStatusCode();
            delegationToken = (await AuthTestHelper.ReadJsonAsync(delegation)).GetProperty("token").GetString();
        }
        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var body = new Dictionary<string, string> { ["space"] = space, ["credentialKey"] = P256Keys.FormatPublicKey(holder.ExportParameters(false).Q) };
        if (delegationToken is not null)
            body["delegationToken"] = delegationToken;
        return await ErrorAsync(client, null, "authorizeSpaceSync", body);
    }

    /// <summary>Announces a write in the writer's own repo, as their PDS would. Returns whether the group accepted it.</summary>
    internal static async Task<bool> NotifyAsync(HttpClient client, AccountInfo writer, string space, string? rev = null)
    {
        string proof;
        using (var scope = Factory.Services.CreateScope())
            proof = scope.ServiceProvider.GetRequiredService<ServiceJwtBuilder>().CreateServiceJwt(writer.Did,
                space.Split('/')[1] + "#atproto_pds", SpaceFederationService.NotifyRepo);
        var digest = Convert.ToBase64String(SHA256.HashData("test writer data"u8)).TrimEnd('=');
        using var response = await SendAsync(client, proof, "com.atproto.space.notifyRepoUpdate", JsonContent.Create(new
        {
            space, repo = writer.Did, repoRev = rev ?? TID.NextStr(), data = new Dictionary<string, string> { ["$bytes"] = digest }
        }));
        return response.IsSuccessStatusCode;
    }

    internal static async Task<bool> IsWriterAsync(AccountInfo group, AccountInfo writer, string space, TestWebAppFactory? host = null) =>
        await WriterAsync(group, writer, space, host) is { Removed: false };

    internal static async Task<SpaceWriter?> WriterAsync(AccountInfo group, AccountInfo writer, string space, TestWebAppFactory? host = null)
    {
        using var scope = (host ?? Factory).Services.CreateScope();
        await using var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(group.Did);
        SpaceReference.TryParse(space, out var reference);
        return (await actor.SpaceAuthority.ListWritersAsync(reference!, null, 100, default)).SingleOrDefault(row => row.Did == writer.Did);
    }

    internal static async Task<List<JsonElement>> RecordsAsync(AccountInfo group, string space, string collection, TestWebAppFactory? host = null)
    {
        using var scope = (host ?? Factory).Services.CreateScope();
        await using var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(group.Did);
        SpaceReference.TryParse(space, out var reference);
        return (await actor.Spaces.ListRecordsAsync(reference!, collection, null, 100, false, default))
            .Select(record => DagCborJson.ToJsonElement(SpaceStar.ReadMap(record.Content))).ToList();
    }

    private static async Task<string[]> IndexAsync(AccountInfo group, TestWebAppFactory? host = null) =>
        (await RecordsAsync(group, Members(group), GroupRecords.Index, host)).Select(record => record.GetProperty("space").GetString()!).ToArray();

    private static async Task<byte[]> ExportAsync(HttpClient client, AccountInfo group, string method, string space)
    {
        var query = "?space=" + Uri.EscapeDataString(space);
        if (method == "getRepo")
            query += "&repo=" + Uri.EscapeDataString(group.Did);
        using var response = await SendAsync(client, group.AccessJwt, "com.atproto.space." + method + query);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static async Task ImportAsync(HttpClient client, string? jwt, string method, byte[] archive)
    {
        var content = new ByteArrayContent(archive);
        content.Headers.ContentType = new MediaTypeHeaderValue(SpaceStar.MediaType);
        using var response = await SendAsync(client, jwt, "com.atproto.space." + method, content);
        response.EnsureSuccessStatusCode();
    }

    internal static async Task OkAsync(HttpClient client, AccountInfo account, string method, object body)
    {
        var error = await ErrorAsync(client, account, method, body);
        if (error is not null)
            throw new InvalidOperationException($"{method} failed with {error}.");
    }

    internal static async Task<string?> ErrorAsync(HttpClient client, AccountInfo? account, string method, object body)
    {
        using var response = await SendAsync(client, account?.AccessJwt, "com.atproto.space." + method, JsonContent.Create(body));
        if (response.IsSuccessStatusCode)
            return null;
        return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("error").GetString();
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, string? jwt, string path, HttpContent? content = null)
    {
        var method = HttpMethod.Get;
        if (content is not null)
            method = HttpMethod.Post;
        using var request = new HttpRequestMessage(method, "/xrpc/" + path) { Content = content };
        if (jwt is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return await client.SendAsync(request);
    }
}
