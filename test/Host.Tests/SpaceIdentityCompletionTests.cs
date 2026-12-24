using BlueNilePds.Core.Did;
using BlueNilePds.Pds.Config;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Repo.Sync;
using BlueNilePds.Pds.ActorStore;
using System.Buffers.Text;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BlueNilePds.Host.Tests;

public class SpaceIdentityCompletionTests
{
    private static readonly TestWebAppFactory Factory = new();
    private static readonly TestLexicons Lexicons = new();
    private static readonly Lazy<Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>> OAuthFactory =
        new(() => new TestWebAppFactory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILexiconDocumentResolver>(Lexicons))));

    [Test]
    public async Task ExistingAccountEnrollmentAndRotationPreserveThePublishedKeyUntilCutover()
    {
        using var client = Factory.CreateClient();
        var account = await CreateAccountAsync(client);
        using var scope = Factory.Services.CreateScope();
        var keys = scope.ServiceProvider.GetRequiredService<ActorKemKeys>();
        var current = keys.GetPublicKey(account.Did)!;
        // Recreate the publication state of an account created before Spaces.
        var plc = scope.ServiceProvider.GetRequiredService<PlcClient>();
        var currentOperation = (await plc.GetCurrentOperationAsync(account.Did))!.Value;
        var previous = currentOperation.Operation;
        previous.VerificationMethods.Remove(SpaceKem.VerificationMethod);
        var legacy = new AtProtoOp
        {
            Type = previous.Type, AlsoKnownAs = previous.AlsoKnownAs, Prev = currentOperation.Cid,
            RotationKeys = previous.RotationKeys, Services = previous.Services,
            VerificationMethods = previous.VerificationMethods
        };
        var signer = scope.ServiceProvider.GetRequiredService<SecretsConfig>().PlcRotationKey;
        await plc.SendOperationAsync(account.Did, new SignedOp<AtProtoOp>
        {
            Op = legacy,
            Sig = await Operations.GetSignatureAsync(legacy.ToCborObject(), signer)
        });

        using var enroll = await SendAdminAsync(client, "enroll", new { did = account.Did });
        enroll.EnsureSuccessStatusCode();
        var enrolled = (await AuthTestHelper.ReadJsonAsync(enroll)).GetProperty("accounts")[0];
        await Assert.That(enrolled.GetProperty("status").GetString()).IsEqualTo("published");
        await Assert.That(enrolled.GetProperty("kemKey").GetString()).IsEqualTo(current);

        var staged = keys.StageRotation(account.Did);
        await Assert.That(staged).IsNotEqualTo(current);
        await Assert.That(keys.StageRotation(account.Did)).IsEqualTo(staged);
        using (var old = keys.OpenPublished(account.Did, current))
            await Assert.That(old).IsNotNull();

        using var rotate = await SendAdminAsync(client, "rotate", new { did = account.Did, expectedKemKey = current });
        rotate.EnsureSuccessStatusCode();
        var result = await AuthTestHelper.ReadJsonAsync(rotate);
        await Assert.That(result.GetProperty("status").GetString()).IsEqualTo("published");
        await Assert.That(result.GetProperty("kemKey").GetString()).IsEqualTo(staged);
        await Assert.That(keys.GetPendingKey(account.Did)).IsNull();
        await Assert.That(keys.OpenPublished(account.Did, current)).IsNull();

        using var retry = await SendAdminAsync(client, "rotate", new { did = account.Did, expectedKemKey = current });
        var repeated = await AuthTestHelper.ReadJsonAsync(retry);
        await Assert.That(repeated.GetProperty("kemKey").GetString()).IsEqualTo(staged);
    }

    [Test]
    public async Task PermissionSetGrantsAreScopedAndSnapshottedUntilRefresh()
    {
        using var client = OAuthFactory.Value.CreateClient();
        var account = await CreateAccountAsync(client);
        const string verifier = "spaces-test-verifier";
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        const string scope = "atproto include:com.example.calendarPermissions";
        var requestUrl = "/oauth/authorize?client_id=calendar&redirect_uri=https%3A%2F%2Fapp.example%2Fcb" +
            "&response_type=code&code_challenge=" + challenge + "&scope=" + Uri.EscapeDataString(scope);

        using var authorization = await client.GetAsync(requestUrl);
        authorization.EnsureSuccessStatusCode();
        var auth = await AuthTestHelper.ReadJsonAsync(authorization);
        await Assert.That(auth.GetProperty("permission_sets")[0].GetProperty("title").GetString()).IsEqualTo("Calendar");
        await Assert.That(auth.GetProperty("space_permissions").GetArrayLength()).IsEqualTo(1);

        using var consent = new HttpRequestMessage(HttpMethod.Post, "/oauth/authorize/consent")
        {
            Content = JsonContent.Create(new { authorizationId = auth.GetProperty("authorization_id").GetString(), approveSpacePermissions = true })
        };
        consent.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        using var approved = await client.SendAsync(consent);
        approved.EnsureSuccessStatusCode();
        var redirect = (await AuthTestHelper.ReadJsonAsync(approved)).GetProperty("redirect").GetString()!;
        var code = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(redirect).Query)["code"].ToString();

        Lexicons.Action = "read";
        using var exchange = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier
        }));
        exchange.EnsureSuccessStatusCode();
        var original = await AuthTestHelper.ReadJsonAsync(exchange);
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(original.GetProperty("accessToken").GetString());
        await Assert.That(jwt.Claims.Single(claim => claim.Type == "space_grants").Value)
            .IsEqualTo("space:com.example.calendar?action=read_self");

        using var refresh = await client.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = original.GetProperty("refreshToken").GetString()!
        }));
        refresh.EnsureSuccessStatusCode();
        var renewed = await AuthTestHelper.ReadJsonAsync(refresh);
        jwt = new JwtSecurityTokenHandler().ReadJwtToken(renewed.GetProperty("accessToken").GetString());
        await Assert.That(jwt.Claims.Single(claim => claim.Type == "space_grants").Value)
            .IsEqualTo("space:com.example.calendar?action=read");
        await Assert.That(renewed.GetProperty("scope").GetString()).IsEqualTo(scope);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VerifiesAttestationWithInlineOrRemoteKeysAndRejectsReplay(bool useRemoteKeys)
    {
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "SpaceReference.json")));
        var vector = fixture.RootElement;
        var key = P256Keys.ReadPublicKey(vector.GetProperty("issuerKey").GetString()!);
        const string id = "https://app.example/client.json";
        var jwks = new { keys = new[] { new { kid = "test", kty = "EC", crv = "P-256", alg = "ES256",
            x = Base64Url.EncodeToString(key.Q.X!), y = Base64Url.EncodeToString(key.Q.Y!) } } };
        var metadata = new Dictionary<string, object>
        {
            ["client_id"] = id, ["token_endpoint_auth_method"] = "private_key_jwt", ["token_endpoint_auth_signing_alg"] = "ES256"
        };
        if (useRemoteKeys)
            metadata["jwks_uri"] = "https://app.example/jwks.json";
        else
            metadata["jwks"] = jwks;

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AccountManagerDb>().UseSqlite(connection).Options;
        await using var first = new AccountManagerDb(options);
        await first.Database.MigrateAsync();
        using var client = new HttpClient(new MetadataHandler(metadata, jwks));
        var clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("iat").GetInt64()));
        var service = new ClientAttestationVerifier(new PublicMetadataClient(client), first, clock);
        var token = vector.GetProperty("attestation").GetString()!;
        await Assert.That(SpaceReference.TryParse(vector.GetProperty("space").GetString(), out var space)).IsTrue();
        await Assert.That(SpaceReference.TryParse("at:space/did:example:other/com.example.forum/general", out var wrong)).IsTrue();
        await Assert.That(await service.VerifyAsync(token, wrong!)).IsNull();
        var parts = token.Split('.');
        parts[2] = (parts[2][0] == 'A' ? "B" : "A") + parts[2][1..];
        await Assert.That(await service.VerifyAsync(string.Join('.', parts), space!)).IsNull();
        await Assert.That(await service.VerifyAsync(token, space!)).IsEqualTo(id);

        await using var second = new AccountManagerDb(options);
        var reopened = new ClientAttestationVerifier(new PublicMetadataClient(client), second, clock);
        await Assert.That(await reopened.VerifyAsync(token, space!)).IsNull();
    }

    [Test]
    public async Task LexiconProofAuthenticatesTheRequestedRepoPath()
    {
        using var client = Factory.CreateClient();
        var account = await CreateAccountAsync(client);
        const string collection = "com.atproto.lexicon.schema";
        const string id = "com.example.calendarPermissions";
        using var create = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.createRecord")
        {
            Content = JsonContent.Create(new
            {
                repo = account.Did, collection, rkey = id,
                record = new Dictionary<string, object>
                {
                    ["$type"] = collection, ["lexicon"] = 1, ["id"] = id,
                    ["defs"] = new { main = new { type = "permission-set", permissions = Array.Empty<object>() } }
                }
            })
        };
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        using var response = await client.SendAsync(create);
        response.EnsureSuccessStatusCode();
        var proof = await client.GetByteArrayAsync(
            $"/xrpc/com.atproto.sync.getRecord?did={account.Did}&collection={collection}&rkey={id}");

        using var scope = Factory.Services.CreateScope();
        var signingKey = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().KeyPair(account.Did).Did();
        var record = await Consumer.ReadVerifiedRecordAsync(proof, account.Did, signingKey, collection + "/" + id);
        await Assert.That(DagCborJson.ToJsonElement(record).GetProperty("id").GetString()).IsEqualTo(id);
        await Assert.That(async () => await Consumer.ReadVerifiedRecordAsync(
            proof, account.Did, signingKey, collection + "/com.example.other")).Throws<BlueNilePds.Core.Repo.RepoException>();

        proof[^1] ^= 1;
        await Assert.That(async () => await Consumer.ReadVerifiedRecordAsync(
            proof, account.Did, signingKey, collection + "/" + id)).Throws<BlueNilePds.Core.Repo.RepoException>();
    }

    private sealed class TestLexicons : ILexiconDocumentResolver
    {
        public string Action { get; set; } = "read_self";
        public Task<JsonElement> ResolveAsync(string nsid, CancellationToken cancellationToken) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                lexicon = 1, id = nsid,
                defs = new { main = new
                {
                    type = "permission-set", title = "Calendar",
                    permissions = new[]
                    {
                        new { type = "permission", resource = "space", spaceType = "com.example.calendar", action = new[] { Action } },
                        new { type = "permission", resource = "space", spaceType = "com.other.calendar", action = new[] { "read" } }
                    }
                } }
            }));
    }

    private sealed class MetadataHandler(object metadata, object keys) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(request.RequestUri!.AbsolutePath == "/jwks.json" ? keys : metadata)
            });
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task<HttpResponseMessage> SendAdminAsync(HttpClient client, string route, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/spaces/kem/" + route) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = AuthenticationHeaderValue.Parse(AuthTestHelper.GetAdminBasicAuth());
        return await client.SendAsync(request);
    }

    private static Task<AccountInfo> CreateAccountAsync(HttpClient client)
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        return AccountHelper.CreateAccountAsync(client, handle: $"space{name}.test", email: $"space{name}@test.test");
    }
}
