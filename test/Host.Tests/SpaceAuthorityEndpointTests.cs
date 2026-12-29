using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using Secp256k1Keypair = BlueNilePds.Core.Crypto.Secp256k1.Secp256k1Keypair;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Xrpc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace BlueNilePds.Host.Tests;

public class SpaceAuthorityEndpointTests
{
    private static readonly Secp256k1Keypair ExternalMemberKey = Secp256k1Keypair.Create(exportable: false);
    private static readonly ManagingAppHandler Manager = new() { MemberKey = ExternalMemberKey.Did()["did:key:".Length..] };
    private static readonly SpaceAuthorityTestFactory Factory = new(Manager);
    private const string SpaceType = "com.example.forum";
    private static string HolderKey(ECDsa key) => P256Keys.FormatPublicKey(key.ExportParameters(false).Q);

    [Test]
    public async Task MemberCanExchangeOneDelegationForACredentialBoundToTheirKey()
    {
        using var client = Factory.CreateClient();
        var owner = await CreateAccountAsync(client);
        var member = await CreateAccountAsync(client);
        var space = await CreateSpaceAsync(client, owner, new { @type = AuthorityPolicy.Member, publishMembers = true, publishPolicy = true });
        await OkAsync(client, owner, "com.atproto.memberspace.putMembers", new
        {
            space, members = new[] { new { did = member.Did, read = false, write = true }, new { did = member.Did, read = true, write = false } }
        });

        using var memberPage = await SendAsync(client, owner, "com.atproto.memberspace.listMembers", SpaceQuery(space));
        var result = await AuthTestHelper.ReadJsonAsync(memberPage);
        await Assert.That(result.GetProperty("cursor").GetString()).IsEqualTo(member.Did);
        var membership = result.GetProperty("members")[0];
        await Assert.That(membership.GetProperty("read").GetBoolean()).IsTrue();
        await Assert.That(membership.GetProperty("write").GetBoolean()).IsFalse();

        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credentialKey = HolderKey(holder);
        var delegationToken = await GetDelegationAsync(client, member, space);
        using var response = await SendAsync(client, null, "com.atproto.space.authorizeSpaceSync", body: new { space, credentialKey, delegationToken });
        response.EnsureSuccessStatusCode();
        var authorization = await AuthTestHelper.ReadJsonAsync(response);
        var token = authorization.GetProperty("credential").GetString();
        var rev = authorization.GetProperty("spaceRev").GetString();
        var authHeader = "Atproto-Space-Credential " + token;
        const string components = "(\"authorization\" \"atproto-space-audience\");tag=\"atproto-space-credential\"";
        var input = $"\"authorization\": {authHeader}\n\"atproto-space-audience\": {owner.Did}\n\"@signature-params\": {components}";
        var signature = Convert.ToBase64String(holder.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        using var scope = Factory.Services.CreateScope();
        var publicKey = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().KeyPair(owner.Did).Did();
        await Assert.That(SpaceReference.TryParse(space, out var reference)).IsTrue();
        var verified = await new SpaceCredentialVerifier(TimeProvider.System).VerifyRequestAsync(authHeader, owner.Did,
            "sig=" + components, "sig=:" + signature + ":", reference!, owner.Did,
            (did, _, _) => Task.FromResult(did == owner.Did ? publicKey : null), (_, _, _) => Task.FromResult(false));
        await Assert.That(verified?.HolderKey).IsEqualTo(credentialKey);
        await Assert.That(rev).IsNotNull();

        using var replay = await SendAsync(client, null, "com.atproto.space.authorizeSpaceSync", body: new { space, credentialKey, delegationToken });
        await AssertErrorAsync(replay, "InvalidDelegationToken");

        using var listing = await SendAsync(client, owner, "com.atproto.space.listSpaces", "?spaceType=" + SpaceType);
        listing.EnsureSuccessStatusCode();
        var item = (await AuthTestHelper.ReadJsonAsync(listing)).GetProperty("spaces")[0];
        await Assert.That(item.GetProperty("space").GetString()).IsEqualTo(space);
        await Assert.That(item.GetProperty("spaceRev").GetString()).IsEqualTo(rev);
        await Assert.That(item.GetProperty("data").GetProperty("$bytes").GetString()).IsNotNull();

        await OkAsync(client, owner, "com.atproto.memberspace.removeMembers", new { space, dids = new[] { member.Did } });
        using var removed = await SendAsync(client, null, "com.atproto.space.authorizeSpaceSync",
            body: new { space, credentialKey, delegationToken = await GetDelegationAsync(client, member, space) });
        await AssertErrorAsync(removed, "SpaceNotFound");

        await OkAsync(client, owner, "com.atproto.space.deleteSpace", new { space });
        using var deleted = await SendAsync(client, null, "com.atproto.space.authorizeSpaceSync", body: new { space, credentialKey, delegationToken });
        await AssertErrorAsync(deleted, "SpaceDeleted");
    }

    [Test]
    public async Task PolicyChangesWithdrawPublishedRecordsAndEnforceTheAppAllowlist()
    {
        using var client = Factory.CreateClient();
        var owner = await CreateAccountAsync(client);
        var outsider = await CreateAccountAsync(client);
        var space = await CreateSpaceAsync(client, owner, new { @type = AuthorityPolicy.Member, publicRead = true, publishPolicy = true, publishMembers = true });
        await OkAsync(client, owner, "com.atproto.memberspace.putMembers", new
        {
            space, members = new[] { new { did = outsider.Did, read = false, write = false } }
        });
        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credentialKey = HolderKey(holder);
        await OkAsync(client, null, "com.atproto.space.authorizeSpaceSync", new { space, credentialKey });
        await OkAsync(client, null, "com.atproto.space.authorizeSpaceSync",
            new { space, credentialKey, delegationToken = await GetDelegationAsync(client, outsider, space) });

        using var otherOwner = await SendAsync(client, outsider, "com.atproto.space.getSpace", SpaceQuery(space));
        await AssertErrorAsync(otherOwner, "NotAuthorized");
        using var scope = Factory.Services.CreateScope();
        await using var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(owner.Did);
        await Assert.That(SpaceReference.TryParse(space, out var reference)).IsTrue();
        var policyUri = RecordUri(reference!, owner.Did, SpaceWriterRepository.PolicyCollection, "self");
        var memberUri = RecordUri(reference!, owner.Did, SpaceWriterRepository.MemberCollection, outsider.Did);
        await Assert.That(await actor.Spaces.GetRecordAsync(policyUri)).IsNotNull();
        await Assert.That(await actor.Spaces.GetRecordAsync(memberUri)).IsNotNull();
        await Assert.That(async () => await actor.Spaces.ApplyWritesAsync(reference!, [new(memberUri, SpaceWriteAction.Delete)]))
            .Throws<XRPCError>();

        await OkAsync(client, owner, "com.atproto.space.updateSpace", new
        {
            space, policy = Policy(new { @type = AuthorityPolicy.Member, publicRead = true, allowedApps = new[] { "https://app.example.com/client.json" } })
        });
        using var blockedApp = await SendAsync(client, null, "com.atproto.space.authorizeSpaceSync", body: new { space, credentialKey });
        await AssertErrorAsync(blockedApp, "AppNotAuthorized");
        await Assert.That(await actor.Spaces.GetRecordAsync(policyUri)).IsNull();
        await Assert.That(await actor.Spaces.GetRecordAsync(memberUri)).IsNull();

        await OkAsync(client, owner, "com.atproto.space.updateSpace", new { space, policy = Policy(new { @type = AuthorityPolicy.Personal }) });
        using var wrongPolicy = await SendAsync(client, owner, "com.atproto.memberspace.listMembers", SpaceQuery(space));
        await AssertErrorAsync(wrongPolicy, "PolicyMismatch");
        await OkAsync(client, null, "com.atproto.space.authorizeSpaceSync",
            new { space, credentialKey, delegationToken = await GetDelegationAsync(client, owner, space) });
        using var unknown = await SendAsync(client, owner, "com.atproto.space.updateSpace",
            body: new { space, policy = Policy(new { @type = "com.example.unknown" }) });
        await AssertErrorAsync(unknown, "UnsupportedPolicy");

        await OkAsync(client, owner, "com.atproto.space.updateSpace", new { space, policy = Policy(new { @type = AuthorityPolicy.Member }) });
        using var members = await SendAsync(client, owner, "com.atproto.memberspace.listMembers", SpaceQuery(space));
        await Assert.That((await AuthTestHelper.ReadJsonAsync(members)).GetProperty("members").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task ManagedPolicyDistinguishesDenialFromAnUnavailableService()
    {
        using var client = Factory.CreateClient();
        var owner = await CreateAccountAsync(client);
        var space = await CreateSpaceAsync(client, owner, new { @type = AuthorityPolicy.Managed, managingApp = "did:web:manager.example.com#service" });
        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credentialKey = HolderKey(holder);
        using var allowed = await SendAsync(client, null, "com.atproto.space.authorizeSpaceSync", body: new { space, credentialKey });
        allowed.EnsureSuccessStatusCode();
        await Assert.That((await AuthTestHelper.ReadJsonAsync(allowed)).TryGetProperty("spaceRev", out _)).IsFalse();
        await Assert.That(Manager.Space).IsEqualTo(space);

        using var jwt = JsonDocument.Parse(Base64Url.DecodeFromChars(Manager.ServiceToken!.Split('.')[1]));
        await Assert.That(jwt.RootElement.GetProperty("aud").GetString()).IsEqualTo("did:web:manager.example.com#service");
        await Assert.That(jwt.RootElement.GetProperty("iss").GetString()).IsEqualTo(owner.Did);
        await Assert.That(jwt.RootElement.GetProperty("lxm").GetString()).IsEqualTo("com.atproto.managedspace.checkAccess");

        Manager.Read = false;
        using var denied = await SendAsync(client, null, "com.atproto.space.authorizeSpaceSync", body: new { space, credentialKey });
        await AssertErrorAsync(denied, "SpaceNotFound");
        Manager.Unavailable = true;
        using var unavailable = await SendAsync(client, null, "com.atproto.space.authorizeSpaceSync", body: new { space, credentialKey });
        await Assert.That(unavailable.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await AssertErrorAsync(unavailable, "UpstreamFailure");
        await OkAsync(client, null, "com.atproto.space.authorizeSpaceSync",
            new { space, credentialKey, delegationToken = await GetDelegationAsync(client, owner, space) });
    }

    [Test]
    public async Task AuthorityVerifiesDelegationFromAnExternallyHostedMember()
    {
        const string remoteDid = "did:web:member.example.com";
        using var client = Factory.CreateClient();
        var owner = await CreateAccountAsync(client);
        var space = await CreateSpaceAsync(client, owner, new { @type = AuthorityPolicy.Member });
        await OkAsync(client, owner, "com.atproto.memberspace.putMembers", new
        {
            space, members = new[] { new { did = remoteDid, read = true, write = false } }
        });

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
            new { typ = "atproto-space-delegation+jwt", kid = "#atproto", alg = ExternalMemberKey.JwtAlg }));
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = remoteDid, sub = space, aud = owner.Did + "#atproto_pds", iat = now, exp = now + 60, jti = Guid.NewGuid().ToString("N")
        }));
        var input = header + "." + payload;
        var delegationToken = input + "." + Base64Url.EncodeToString(ExternalMemberKey.Sign(Encoding.ASCII.GetBytes(input)));
        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await OkAsync(client, null, "com.atproto.space.authorizeSpaceSync",
            new { space, credentialKey = HolderKey(holder), delegationToken });
    }

    private static SpaceRecordUri RecordUri(SpaceReference space, string did, string collection, string key) =>
        SpaceRecordUri.TryParse($"{space}/{did}/{collection}/{key}", out var uri)
            ? uri : throw new InvalidOperationException("Invalid test record URI.");

    private static Task<AccountInfo> CreateAccountAsync(HttpClient client) => AccountHelper.CreateAccountAsync(client);

    private static async Task<string> CreateSpaceAsync(HttpClient client, AccountInfo owner, object policy)
    {
        var space = $"at:space/{owner.Did}/{SpaceType}/self";
        using var response = await SendAsync(client, owner, "com.atproto.space.createSpace",
            body: new { spaceType = SpaceType, skey = "self", policy = Policy(policy) });
        response.EnsureSuccessStatusCode();
        await Assert.That((await AuthTestHelper.ReadJsonAsync(response)).GetProperty("space").GetString()).IsEqualTo(space);
        return space;
    }

    private static Dictionary<string, JsonElement> Policy(object value) =>
        JsonSerializer.SerializeToElement(value).EnumerateObject()
            .ToDictionary(field => field.Name == "type" ? "$type" : field.Name, field => field.Value);

    private static async Task<string> GetDelegationAsync(HttpClient client, AccountInfo member, string space)
    {
        using var response = await SendAsync(client, member, "com.atproto.space.getDelegationToken", SpaceQuery(space));
        response.EnsureSuccessStatusCode();
        return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("token").GetString()!;
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, string name)
    {
        await Assert.That(response.IsSuccessStatusCode).IsFalse();
        await Assert.That((await AuthTestHelper.ReadJsonAsync(response)).GetProperty("error").GetString()).IsEqualTo(name);
    }

    private static async Task OkAsync(HttpClient client, AccountInfo? account, string method, object body)
    {
        using var response = await SendAsync(client, account, method, body: body);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, AccountInfo? account, string method, string query = "", object? body = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, "/xrpc/" + method + query);
        if (account is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static string SpaceQuery(string space) => "?space=" + Uri.EscapeDataString(space);

    [Test]
    public async Task AWriterTheManagingAppRefusedDoesNotComeBackWithTheirTakedown()
    {
        var manager = new ManagingAppHandler { Write = true };
        using var factory = new SpaceAuthorityTestFactory(manager);
        using var client = factory.CreateClient();
        var owner = await GroupSpaceTests.CreateGroupAsync(client);
        var (refused, kept) = (await CreateAccountAsync(client), await CreateAccountAsync(client));
        var space = await CreateSpaceAsync(client, owner, new { @type = AuthorityPolicy.Managed, managingApp = "did:web:manager.example.com#service" });
        async Task<bool> AdmitAsync(AccountInfo writer)
        {
            using var scope = factory.Services.CreateScope();
            SpaceReference.TryParse(space, out var reference);
            try
            {
                await scope.ServiceProvider.GetRequiredService<BlueNilePds.Host.Services.SpaceFederationService>()
                    .AdmitAsync(reference!, writer.Did, BlueNilePds.Core.Common.TID.NextStr(), new byte[32], default);
                return true;
            }
            catch (XRPCError e) when (e.Error == "NotAuthorized")
            {
                return false;
            }
        }

        foreach (var (writer, rkey) in new[] { (refused, "3jzfcijpj2z2a"), (kept, "3jzfcijpj2z2b") })
        {
            await Assert.That(await AdmitAsync(writer)).IsTrue();
            await GroupSpaceTests.PutAsync(client, owner, GroupRecords.Label, rkey, new { uri = writer.Did, val = "!takedown", cts = GroupSpaceTests.CreatedAt });
            await Assert.That(await GroupSpaceTests.IsWriterAsync(owner, writer, space, factory)).IsFalse();
        }
        manager.Write = false;
        await Assert.That(await AdmitAsync(refused)).IsFalse();
        foreach (var rkey in new[] { "3jzfcijpj2z2a", "3jzfcijpj2z2b" })
            await GroupSpaceTests.OkAsync(client, owner, "deleteRecord", new { space = GroupSpaceTests.Members(owner), repo = owner.Did, collection = GroupRecords.Label, rkey });
        await Assert.That(await GroupSpaceTests.IsWriterAsync(owner, refused, space, factory)).IsFalse();
        await Assert.That(await GroupSpaceTests.IsWriterAsync(owner, kept, space, factory)).IsTrue();

        manager.Write = true;
        await Assert.That(await AdmitAsync(refused)).IsTrue();
        await Assert.That(await GroupSpaceTests.IsWriterAsync(owner, refused, space, factory)).IsTrue();
    }

    private sealed class SpaceAuthorityTestFactory(ManagingAppHandler manager) : TestWebAppFactory(new Dictionary<string, string?> { ["Config:PDS_GROUPS_ENABLED"] = "true" })
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<PublicMetadataClient>();
                services.AddSingleton(_ => new PublicMetadataClient(new HttpClient(manager, disposeHandler: false)));
            });
            return base.CreateHost(builder);
        }
    }

    private sealed class ManagingAppHandler : HttpMessageHandler
    {
        public bool Read { get; set; } = true;
        public bool Write { get; set; }
        public string? MemberKey { get; init; }
        public bool Unavailable { get; set; }
        public string? Space { get; private set; }
        public string? ServiceToken { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "member.example.com" && uri.AbsolutePath == "/.well-known/did.json")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        id = "did:web:member.example.com",
                        verificationMethod = new[] { new { id = "#atproto", type = "Multikey", controller = "did:web:member.example.com", publicKeyMultibase = MemberKey } }
                    })
                });

            if (uri.AbsolutePath == "/.well-known/did.json")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        id = "did:web:manager.example.com",
                        service = new[] { new { id = "#service", type = "SpaceManager", serviceEndpoint = "https://manager.example.com" } }
                    })
                });

            if (uri.AbsolutePath != "/xrpc/com.atproto.managedspace.checkAccess" || Unavailable)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            Space = QueryHelpers.ParseQuery(uri.Query)["space"];
            ServiceToken = request.Headers.Authorization?.Parameter;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { read = Read, write = Write }) });
        }
    }
}
