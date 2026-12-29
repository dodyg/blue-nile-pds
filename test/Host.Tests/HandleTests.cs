using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Core.Crypto.Secp256k1;
using BlueNilePds.Core.Did;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.Sequencer;
using BlueNilePds.Pds.Sequencer.Types;
using Microsoft.Extensions.DependencyInjection;

namespace BlueNilePds.Host.Tests;

public class HandleTests
{
    private static readonly TestWebAppFactory Factory = new();
    private HttpClient Client => Factory.CreateClient();

    private string UniqueHandle() => $"u{Guid.NewGuid():N}"[..10] + ".test";
    private string UniqueEmail() => $"e{Guid.NewGuid():N}"[..12] + "@test.test";

    [Test]
    public async Task ResolveHandle_ByHandle_ReturnsDid()
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());

        var response = await Client.GetAsync($"/xrpc/com.atproto.identity.resolveHandle?handle={account.Handle}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var json = await AuthTestHelper.ReadJsonAsync(response);
        await Assert.That(json.GetProperty("did").GetString()).IsEqualTo(account.Did);
    }

    [Test]
    public async Task ResolveHandle_UnknownHandle_ReturnsError()
    {
        var response = await Client.GetAsync("/xrpc/com.atproto.identity.resolveHandle?handle=nonexistent.test");

        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task UpdateHandle_Succeeds()
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());
        var newHandle = UniqueHandle();

        var body = new Dictionary<string, object?> { ["handle"] = newHandle };
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.identity.updateHandle")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UpdateHandle_ChangesOnlyTheHandleOfTheDid(bool byAdmin)
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());
        await using var scope = Factory.Services.CreateAsyncScope();
        var plc = scope.ServiceProvider.GetRequiredService<PlcClient>();
        var created = (await plc.GetCurrentOperationAsync(account.Did))!.Value;
        var ownKey = Secp256k1Keypair.Create(false).Did();
        // As an earlier version left it: the rotation key stands where the signing key belongs.
        await plc.SendOperationAsync(account.Did, new SignedOp<AtProtoOp>
        {
            Sig = "sig",
            Op = new AtProtoOp
            {
                Type = "plc_operation", Prev = created.Cid, Services = created.Operation.Services,
                RotationKeys = [ownKey, .. created.Operation.RotationKeys],
                AlsoKnownAs = ["https://site.example", .. created.Operation.AlsoKnownAs, "at://second.example"],
                VerificationMethods = new(created.Operation.VerificationMethods) { ["atproto"] = created.Operation.RotationKeys[0], ["other"] = ownKey }
            }
        });
        var last = (await plc.GetCurrentOperationAsync(account.Did))!.Value;

        var handle = UniqueHandle();
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.identity.updateHandle");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        object body = new { handle };
        if (byAdmin)
        {
            request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.admin.updateAccountHandle");
            request.Headers.Add("Authorization", AuthTestHelper.GetAdminBasicAuth());
            body = new { did = account.Did, handle };
        }
        request.Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
        await Assert.That((await Client.SendAsync(request)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var after = (await plc.GetCurrentOperationAsync(account.Did))!.Value.Operation;
        await Assert.That(after.Prev).IsEqualTo(last.Cid);
        await Assert.That(after.AlsoKnownAs.SequenceEqual(["https://site.example", "at://" + handle, "at://second.example"])).IsTrue();
        await Assert.That(after.RotationKeys.SequenceEqual(last.Operation.RotationKeys)).IsTrue();
        var signingKey = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().KeyPair(account.Did).Did();
        await Assert.That(created.Operation.VerificationMethods["atproto"]).IsEqualTo(signingKey);
        await Assert.That(after.VerificationMethods).IsEquivalentTo(new Dictionary<string, string>(created.Operation.VerificationMethods) { ["other"] = ownKey });
        await Assert.That(after.Services["atproto_pds"].Endpoint).IsEqualTo(created.Operation.Services["atproto_pds"].Endpoint);
    }

    [Test]
    public async Task HandleUpdate_KeepsAKemKeyThatIsPublishedButNotConfirmed()
    {
        var last = BlueNilePds.Core.Did.Operations.FormatAtProtoOp("did:key:ours", "old.example", "https://here.example", ["did:key:rotation"], null, "new");
        AtProtoOp Next(string? pending) => BlueNilePds.Core.Did.Operations.FormatHandleUpdate(last, "cid", "new.example", "https://here.example", "did:key:ours", "old", pending);
        await Assert.That(Next("new").VerificationMethods).IsEquivalentTo(last.VerificationMethods);
        await Assert.That(Next("another").VerificationMethods.ContainsValue("old")).IsTrue();
        await Assert.That(Next(null).VerificationMethods.ContainsValue("old")).IsTrue();
    }

    [Test]
    public async Task AWebDid_MovesHereAndTakesAHandleItsDocumentNames()
    {
        const string did = "did:web:person.example";
        var apps = new AppDirectory();
        await using var factory = new TestWebAppFactory();
        await using var host = apps.Attach(factory);
        using var client = host.CreateClient();
        var key = Secp256k1Keypair.Create(true);
        var (first, second) = (UniqueHandle(), UniqueHandle());
        void Publish(string handle) => apps.Documents["https://person.example/.well-known/did.json"] = new Dictionary<string, object>
        {
            ["id"] = did, ["alsoKnownAs"] = new[] { "at://" + handle },
            ["verificationMethod"] = new[] { new { id = did + "#atproto", type = "Multikey", controller = did, publicKeyMultibase = key.Did()[8..] } }
        };
        Publish(first);

        static string Part(object value) => System.Buffers.Text.Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var claims = Part(new { typ = "JWT", alg = key.JwtAlg }) + "." + Part(new { iss = did, aud = "did:web:localhost", lxm = "com.atproto.server.createAccount", iat = now, exp = now + 60 });
        var token = claims + "." + System.Buffers.Text.Base64Url.EncodeToString(key.Sign(System.Text.Encoding.ASCII.GetBytes(claims)));
        async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(string method, string? bearer, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/" + method) { Content = System.Net.Http.Json.JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (bearer is null)
                request.Headers.Authorization = AuthenticationHeaderValue.Parse(AuthTestHelper.GetAdminBasicAuth());
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (text.Length == 0)
                text = "{}";
            return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
        }

        var (created, account) = await CallAsync("com.atproto.server.createAccount", token, new { did, handle = first, email = UniqueEmail(), password = "test-password-1" });
        await Assert.That(created).IsEqualTo(HttpStatusCode.OK);
        var access = account.GetProperty("accessJwt").GetString();

        var (refused, error) = await CallAsync("com.atproto.identity.updateHandle", access, new { handle = second });
        await Assert.That(refused).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(error.GetProperty("message").GetString()).IsEqualTo("DID is not properly configured for handle");
        Publish(second);
        await Assert.That((await CallAsync("com.atproto.identity.updateHandle", access, new { handle = second })).Status).IsEqualTo(HttpStatusCode.OK);
        Publish(first);
        await Assert.That((await CallAsync("com.atproto.admin.updateAccountHandle", null, new { did, handle = first })).Status).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task HandleUpdate_OfAnAccountHostedElsewhere_KeepsItsKeys()
    {
        var last = BlueNilePds.Core.Did.Operations.FormatAtProtoOp("did:key:theirs", "old.example", "https://other.example", ["did:key:rotation"], null, "kem");
        var next = BlueNilePds.Core.Did.Operations.FormatHandleUpdate(last, "cid", "new.example", "https://here.example", "did:key:ours", "ours");
        await Assert.That(next.VerificationMethods).IsEquivalentTo(last.VerificationMethods);
        await Assert.That(next.AlsoKnownAs.Single()).IsEqualTo("at://new.example");
    }

    [Test]
    public async Task UpdateHandle_InvalidHandle_ReturnsError()
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());

        var body = new Dictionary<string, object?> { ["handle"] = "x" };
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.identity.updateHandle")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task UpdateHandle_TakenHandle_ReturnsError()
    {
        var handle1 = UniqueHandle();
        var handle2 = UniqueHandle();
        await AccountHelper.CreateAccountAsync(Client, handle: handle1, email: UniqueEmail());
        var account2 = await AccountHelper.CreateAccountAsync(Client, handle: handle2, email: UniqueEmail());

        var body = new Dictionary<string, object?> { ["handle"] = handle1 };
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.identity.updateHandle")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account2.AccessJwt);
        var response = await Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task GetRecommendedDidCredentials_ReturnsInfo()
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());

        var request = new HttpRequestMessage(HttpMethod.Get, "/xrpc/com.atproto.identity.getRecommendedDidCredentials");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var json = await AuthTestHelper.ReadJsonAsync(response);
        await Assert.That(json.TryGetProperty("rotationKeys", out _)).IsTrue();
        await Assert.That(json.TryGetProperty("signingKey", out _)).IsTrue();
        await Assert.That(json.GetProperty("alsoKnownAs")[0].GetString()).IsEqualTo("at://" + account.Handle);
        var service = json.GetProperty("services").GetProperty("atproto_pds");
        await Assert.That(service.GetProperty("type").GetString()).IsEqualTo("AtprotoPersonalDataServer");
        await Assert.That(service.GetProperty("endpoint").GetString()).IsEqualTo("http://localhost:2583");
    }

    [Test]
    public async Task GetRecommendedDidCredentials_NamesEveryRotationKeyOfANewAccount()
    {
        var (entryway, recovery) = (Secp256k1Keypair.Create(false).Did(), Secp256k1Keypair.Create(false).Did());
        await using var factory = new TestWebAppFactory(new Dictionary<string, string?>
        {
            ["Config:PDS_ENTRYWAY_PLC_ROTATION_KEY"] = entryway, ["Config:PDS_RECOVERY_DID_KEY"] = recovery
        });
        using var client = factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client, handle: UniqueHandle(), email: UniqueEmail());
        using var request = new HttpRequestMessage(HttpMethod.Get, "/xrpc/com.atproto.identity.getRecommendedDidCredentials");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        using var response = await client.SendAsync(request);
        var keys = (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("rotationKeys").EnumerateArray().Select(key => key.GetString()).ToArray();

        await using var scope = factory.Services.CreateAsyncScope();
        var published = (await scope.ServiceProvider.GetRequiredService<PlcClient>().GetCurrentOperationAsync(account.Did))!.Value.Operation;
        await Assert.That(keys.SequenceEqual(published.RotationKeys)).IsTrue();
        await Assert.That(keys.Contains(entryway) && keys.Contains(recovery) && keys.Length == 3).IsTrue();
    }

    [Test]
    public async Task RequestPlcOperationSignature_Succeeds()
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());

        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.identity.requestPlcOperationSignature");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task SignPlcOperation_WithTheEmailedToken_BuildsTheNextOperation()
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());
        await Assert.That((await IdentityAsync(account, "requestPlcOperationSignature")).Status).IsEqualTo(HttpStatusCode.OK);
        using var scope = Factory.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<AccountManagerDb>().EmailTokens.Single(item => item.Did == account.Did && item.Purpose == EmailToken.EmailTokenPurpose.plc_operation).Token;
        var before = (await scope.ServiceProvider.GetRequiredService<PlcClient>().GetCurrentOperationAsync(account.Did))!.Value;

        // Fields the Lexicon doesn't have are left out of the operation.
        var (status, body) = await IdentityAsync(account, "signPlcOperation", new { token, alsoKnownAs = new[] { "at://" + account.Handle, "at://new.example" }, prev = "made-up", operation = new { prev = "made-up" } });
        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
        var operation = body.GetProperty("operation");
        await Assert.That(operation.GetProperty("prev").GetString()).IsEqualTo(before.Cid);
        await Assert.That(operation.GetProperty("alsoKnownAs")[1].GetString()).IsEqualTo("at://new.example");
        await Assert.That(operation.GetProperty("rotationKeys")[0].GetString()).IsEqualTo(before.Operation.RotationKeys[0]);
        await Assert.That(operation.GetProperty("services").GetProperty("atproto_pds").GetProperty("endpoint").GetString()).IsEqualTo(before.Operation.Services["atproto_pds"].Endpoint);

        var unsigned = System.Text.Json.Nodes.JsonNode.Parse(operation.GetRawText())!.AsObject();
        unsigned.Remove("sig");
        var valid = BlueNilePds.Core.Crypto.Verify.VerifySignature(before.Operation.RotationKeys[0], CanonicalDagCbor.Encode(PeterO.Cbor.CBORObject.FromJSONString(unsigned.ToJsonString())),
            Jose.Base64Url.Decode(operation.GetProperty("sig").GetString()!), null, null);
        await Assert.That(valid).IsTrue();

        await Assert.That((await IdentityAsync(account, "signPlcOperation", new { token })).Body.GetProperty("error").GetString()).IsEqualTo("InvalidToken").Because("a token works once");
        await Assert.That((await IdentityAsync(account, "submitPlcOperation", new { operation })).Status).IsEqualTo(HttpStatusCode.OK);
        var after = (await scope.ServiceProvider.GetRequiredService<PlcClient>().GetCurrentOperationAsync(account.Did))!.Value;
        await Assert.That(after.Operation.AlsoKnownAs[1]).IsEqualTo("at://new.example");
    }

    [Test]
    public async Task SignPlcOperation_AMoveToAnotherServer_MayChangeOrLeaveOutTheKemKey()
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());
        using var newKey = SpaceKem.CreateKey();
        var methods = new Dictionary<string, string> { ["atproto"] = Secp256k1Keypair.Create(false).Did(), [SpaceKem.VerificationMethod] = SpaceKem.GetPublicKey(newKey) };
        var without = new Dictionary<string, string> { ["atproto"] = methods["atproto"] };
        foreach (var verificationMethods in new[] { methods, without })
        {
            using var scope = Factory.Services.CreateScope();
            var token = await scope.ServiceProvider.GetRequiredService<AccountRepository>().CreateEmailTokenAsync(account.Did, EmailToken.EmailTokenPurpose.plc_operation);
            foreach (var here in new[] { "http://localhost:2583", "http://LOCALHOST:2583/" })
            {
                var (kept, refusal) = await IdentityAsync(account, "signPlcOperation", new { token, verificationMethods, services = At(here) });
                await Assert.That(kept).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(refusal.GetProperty("message").GetString()).Contains("KEM key");
            }

            var (moved, body) = await IdentityAsync(account, "signPlcOperation", new { token, verificationMethods, services = At("https://other.example") });
            await Assert.That(moved).IsEqualTo(HttpStatusCode.OK).Because(body.GetRawText());
            var signed = body.GetProperty("operation").GetProperty("verificationMethods").Deserialize<Dictionary<string, string>>()!;
            await Assert.That(signed).IsEquivalentTo(verificationMethods);
        }

        static Dictionary<string, object> At(string endpoint) => new() { ["atproto_pds"] = new { type = "AtprotoPersonalDataServer", endpoint } };
    }

    [Test]
    public async Task SubmitPlcOperation_OnlyTakesOneThatKeepsTheAccountHere()
    {
        var account = await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());
        await using var scope = Factory.Services.CreateAsyncScope();
        var plc = scope.ServiceProvider.GetRequiredService<PlcClient>();
        var current = (await plc.GetCurrentOperationAsync(account.Did))!.Value;
        var other = Secp256k1Keypair.Create(false).Did();
        foreach (var (field, value, refusal) in new (string, JsonNode, string)[]
        {
            ("rotationKeys", new JsonArray(other), "server's rotation key"),
            ("services", new JsonObject(), "Incorrect type"),
            ("services", new JsonObject { ["atproto_pds"] = new JsonObject { ["type"] = "Other", ["endpoint"] = "http://localhost:2583" } }, "Incorrect type"),
            ("services", new JsonObject { ["atproto_pds"] = new JsonObject { ["type"] = "AtprotoPersonalDataServer", ["endpoint"] = "https://other.example" } }, "Incorrect endpoint"),
            ("verificationMethods", With("atproto", other), "Incorrect signing key"),
            ("verificationMethods", With(SpaceKem.VerificationMethod, null), "KEM key"),
            ("alsoKnownAs", new JsonArray("at://other.example", "at://" + account.Handle), "Incorrect handle"),
            ("alsoKnownAs", new JsonArray(), "Incorrect handle")
        })
        {
            var operation = Next();
            operation[field] = value;
            var (status, body) = await IdentityAsync(account, "submitPlcOperation", new { operation });
            await Assert.That(status).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(body.GetProperty("message").GetString()).Contains(refusal);
        }
        await Assert.That((await plc.GetCurrentOperationAsync(account.Did))!.Value.Cid).IsEqualTo(current.Cid);

        var sequencer = scope.ServiceProvider.GetRequiredService<SequencerRepository>();
        var before = await sequencer.CurrentAsync();
        await Assert.That((await IdentityAsync(account, "submitPlcOperation", new { operation = Next() })).Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await sequencer.GetRangeAsync(before, null, null, null)).OfType<TypedIdentityEvt>().Any(item => item.Evt.Did == account.Did && item.Evt.Handle == account.Handle)).IsTrue();

        JsonObject Next()
        {
            var next = JsonNode.Parse(current.Operation.ToCborObject().ToJSONString())!.AsObject();
            next["prev"] = current.Cid;
            next["sig"] = "sig";
            return next;
        }

        JsonObject With(string method, string? key)
        {
            var methods = Next()["verificationMethods"]!.DeepClone().AsObject();
            methods.Remove(method);
            if (key is not null)
                methods[method] = key;
            return methods;
        }
    }

    [Test]
    public async Task SignPlcOperation_WithoutAValidToken_IsRefused()
    {
        var (account, other) = (await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail()), await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail()));
        using var scope = Factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountRepository>();
        var foreign = await accounts.CreateEmailTokenAsync(other.Did, EmailToken.EmailTokenPurpose.plc_operation);
        var elsewhere = await accounts.CreateEmailTokenAsync(account.Did, EmailToken.EmailTokenPurpose.update_email);
        foreach (var token in new[] { null, "", "wrong", foreign, elsewhere })
        {
            var (status, body) = await IdentityAsync(account, "signPlcOperation", new { token });
            await Assert.That(status).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(body.TryGetProperty("operation", out _)).IsFalse();
        }
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> IdentityAsync(AccountInfo account, string method, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.identity." + method);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        using var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (text.Length == 0)
            text = "{}";
        return (response.StatusCode, JsonSerializer.Deserialize<JsonElement>(text));
    }
}
