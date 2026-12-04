using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace BlueNilePds.Host.Tests;

public class SpaceFederationEndpointTests
{
    private const string Prefix = "/xrpc/com.atproto.space.";
    private const string Collection = "com.example.forum.post";
    private const string RemoteDid = "did:web:authority.example.com";
    private static readonly FederationPeer Peer = new();
    private static readonly FederationTestFactory Factory = new();

    [Test]
    public async Task SignedUpdatesRequireWriterAdmissionAndDeliverDurableCallbacks()
    {
        using var client = Factory.CreateClient();
        var authority = await AccountHelper.CreateAccountAsync(client);
        var writer = await AccountHelper.CreateAccountAsync(client);
        var space = await CreateSpaceAsync(client, authority);
        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var token = await RegisterAsync(client, space, holder, "callback-token");

        var revision = TID.NextStr();
        var digest = Convert.ToBase64String(SHA256.HashData("test writer data"u8)).TrimEnd('=');
        var body = new { space, repo = writer.Did, repoRev = revision, data = new Dictionary<string, string> { ["$bytes"] = digest } };
        var proof = ServiceToken(writer.Did, authority.Did + "#atproto_pds", SpaceFederationService.NotifyRepo);
        using var denied = await PostAsync(client, "notifyRepoUpdate", body, proof);
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

        await OkAsync(client, "putMembers", new { space, members = new[] { new { did = writer.Did, read = false, write = true } } },
            authority.AccessJwt, "/xrpc/com.atproto.memberspace.");

        var wrongMethod = ServiceToken(writer.Did, authority.Did, SpaceFederationService.NotifyRevoked);
        using var method = await PostAsync(client, "notifyRepoUpdate", body, wrongMethod);
        await Assert.That(method.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        var wrongAudience = ServiceToken(writer.Did, writer.Did, SpaceFederationService.NotifyRepo);
        using var audience = await PostAsync(client, "notifyRepoUpdate", body, wrongAudience);
        await Assert.That(audience.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

        await OkAsync(client, "notifyRepoUpdate", body, proof);
        await OkAsync(client, "notifyRepoUpdate", body, proof);
        using var page = await CredentialGetAsync(client, "listWriters", "?space=" + Uri.EscapeDataString(space), token, authority.Did, holder);
        page.EnsureSuccessStatusCode();
        var info = await AuthTestHelper.ReadJsonAsync(page);
        var repos = info.GetProperty("repos");
        await Assert.That(repos.GetArrayLength()).IsEqualTo(1);
        await Assert.That(repos[0].GetProperty("data").GetProperty("$bytes").GetString()).IsEqualTo(digest);
        await Assert.That(repos[0].TryGetProperty("prevSpaceRev", out _)).IsFalse();
        var cursor = info.GetProperty("cursor").GetString()!;

        await DispatchAsync(authority.Did);
        var writes = Peer.Callbacks.Where(body => body.GetProperty("space").GetString() == space).ToArray();
        await Assert.That(writes.Length).IsEqualTo(1);
        await Assert.That(writes[0].GetProperty("token").GetString()).IsEqualTo("callback-token");
        await Assert.That(writes[0].GetProperty("update").GetProperty("spaceRev").GetString()).IsEqualTo(cursor);

        await OkAsync(client, "removeWriter", new { space, repo = writer.Did }, authority.AccessJwt);
        await OkAsync(client, "notifyRepoUpdate", body, proof); // Replaying the removed revision cannot re-add the writer.
        using var after = await CredentialGetAsync(client, "listWriters",
            "?space=" + Uri.EscapeDataString(space) + "&cursor=" + Uri.EscapeDataString(cursor), token, authority.Did, holder);
        after.EnsureSuccessStatusCode();
        var removal = (await AuthTestHelper.ReadJsonAsync(after)).GetProperty("repos")[0];
        await Assert.That(removal.GetProperty("$type").GetString()).IsEqualTo("com.atproto.space.defs#repoRemoved");
        await DispatchAsync(authority.Did);
        var removedNotice = Peer.Callbacks.Last(item => item.GetProperty("space").GetString() == space).GetProperty("update");
        await Assert.That(removedNotice.GetProperty("prevSpaceRev").GetString()).IsEqualTo(cursor);

        _ = await RegisterAsync(client, space, holder, "callback-token");
        await Assert.That(Peer.Challenges.Count(value => value == space)).IsEqualTo(1);

        using (var scope = Factory.Services.CreateScope())
        {
            await using var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(authority.Did);
            await actor.TransactDbAsync(db => db.SpaceRegistrations.Where(row => row.Space == space)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Expires, 0L)));
        }
        await OkAsync(client, "notifyRepoUpdate", new { body.space, body.repo, repoRev = TID.NextStr(revision), body.data }, proof);
        await DispatchAsync(authority.Did);
        var expired = Peer.Callbacks.Last(item => item.GetProperty("space").GetString() == space).GetProperty("update");
        await Assert.That(expired.GetProperty("$type").GetString()).IsEqualTo("com.atproto.space.notifySpaceUpdate#registrationExpired");
        _ = await RegisterAsync(client, space, holder, "callback-token");
        await Assert.That(Peer.Challenges.Count(value => value == space)).IsEqualTo(2);

        await OkAsync(client, "deleteSpace", new { space }, authority.AccessJwt);
        await DispatchAsync(authority.Did);
        var deletion = Peer.Callbacks.Last(item => item.GetProperty("space").GetString() == space).GetProperty("update");
        await Assert.That(deletion.GetProperty("$type").GetString()).IsEqualTo("com.atproto.space.notifySpaceUpdate#spaceDeleted");
    }

    [Test]
    public async Task RemoteNotificationRetriesAcrossServiceScopesAndUsesTheAuthorityAudience()
    {
        using var client = Factory.CreateClient();
        var writer = await AccountHelper.CreateAccountAsync(client);
        var space = $"at:space/{RemoteDid}/com.example.forum/{Guid.NewGuid():N}";
        var record = new Dictionary<string, string> { ["$type"] = Collection, ["text"] = "local write" };
        await OkAsync(client, "createRecord", new { space, repo = writer.Did, collection = Collection, record }, writer.AccessJwt);

        await DispatchAsync(writer.Did);
        using (var scope = Factory.Services.CreateScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>();
            await using var actor = provider.Open(writer.Did);
            await actor.TransactDbAsync(async db =>
            {
                var row = await db.SpaceWriterNotifications.SingleAsync(item => item.Space == space);
                await Assert.That(row.Attempts).IsEqualTo(1);
                await Assert.That(row.NextAttempt > 0).IsTrue();
                row.NextAttempt = 0; // Move the scheduled retry forward in this fixture.
                return await db.SaveChangesAsync();
            });
        }

        await DispatchAsync(writer.Did);
        using var reopened = Factory.Services.CreateScope();
        await using var after = reopened.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(writer.Did);
        await Assert.That(await after.TransactDbAsync(db => db.SpaceWriterNotifications.CountAsync(item => item.Space == space)))
            .IsEqualTo(0);
        var notice = Peer.RemoteNotifications.Last(item => item.Body.GetProperty("space").GetString() == space);
        await Assert.That(notice.Body.GetProperty("data").GetProperty("$bytes").GetString()).IsNotNull();
        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(notice.ServiceToken.Split('.')[1]));
        await Assert.That(claims.RootElement.GetProperty("aud").GetString()).IsEqualTo(RemoteDid + "#atproto_pds");
        await Assert.That(claims.RootElement.GetProperty("iss").GetString()).IsEqualTo(writer.Did);
        await Assert.That(claims.RootElement.GetProperty("lxm").GetString()).IsEqualTo(SpaceFederationService.NotifyRepo);
    }

    [Test]
    public async Task RevocationFromTheAuthorityPersistsForTheTargetRepo()
    {
        using var client = Factory.CreateClient();
        var authority = await AccountHelper.CreateAccountAsync(client);
        var repo = await AccountHelper.CreateAccountAsync(client);
        var space = await CreateSpaceAsync(client, authority);
        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var token = await RegisterAsync(client, space, holder, null);
        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(token.Split('.')[1]));
        var id = claims.RootElement.GetProperty("jti").GetString()!;
        var body = new { space, credentials = new[] { id, id } };
        var invalid = ServiceToken(repo.Did, repo.Did, SpaceFederationService.NotifyRevoked);
        using var refused = await PostAsync(client, "notifyCredentialsRevoked", body, invalid);
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        var signed = ServiceToken(authority.Did, repo.Did, SpaceFederationService.NotifyRevoked);
        await OkAsync(client, "notifyCredentialsRevoked", body, signed);
        using var scope = Factory.Services.CreateScope();
        await using var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(repo.Did);
        var revocation = await actor.TransactDbAsync(db => db.SpaceCredentialRevocations.SingleAsync());
        await Assert.That(revocation.CredentialId).IsEqualTo(id);
        await Assert.That(revocation.Expires >= DateTimeOffset.UtcNow.AddMinutes(59).ToUnixTimeSeconds()).IsTrue();

        var query = "?space=" + Uri.EscapeDataString(space) + "&repo=" + repo.Did;
        using var revoked = await CredentialGetAsync(client, "listRecords", query, token, repo.Did, holder);
        await Assert.That(revoked.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await AuthTestHelper.ReadJsonAsync(revoked)).GetProperty("error").GetString()).IsEqualTo("InvalidCredential");

        using var untouched = await CredentialGetAsync(client, "listWriters", "?space=" + Uri.EscapeDataString(space),
            token, authority.Did, holder);
        untouched.EnsureSuccessStatusCode();
    }

    private static async Task<string> CreateSpaceAsync(HttpClient client, AccountInfo owner)
    {
        var policy = new Dictionary<string, object> { ["$type"] = AuthorityPolicy.Member, ["publicRead"] = true };
        await OkAsync(client, "createSpace", new { spaceType = "com.example.forum", skey = "self", policy }, owner.AccessJwt);
        return $"at:space/{owner.Did}/com.example.forum/self";
    }

    private static async Task<string> RegisterAsync(HttpClient client, string space, ECDsa holder, string? registration)
    {
        var credentialKey = P256Keys.FormatPublicKey(holder.ExportParameters(false).Q);
        var notify = registration is null ? null : new { endpoint = "https://syncer.example.com", token = registration };
        using var response = await PostAsync(client, "authorizeSpaceSync", new { space, credentialKey, notify }, null);
        response.EnsureSuccessStatusCode();
        return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("credential").GetString()!;
    }

    private static string ServiceToken(string issuer, string audience, string method)
    {
        using var scope = Factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ServiceJwtBuilder>().CreateServiceJwt(issuer, audience, method);
    }

    private static async Task DispatchAsync(string actor)
    {
        using var scope = Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SpaceFederationService>().DispatchAsync(actor, CancellationToken.None);
    }

    private static async Task OkAsync(HttpClient client, string method, object body, string? bearer, string prefix = Prefix)
    {
        using var response = await PostAsync(client, method, body, bearer, prefix);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string method, object body, string? bearer, string prefix = Prefix)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, prefix + method) { Content = JsonContent.Create(body) };
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> CredentialGetAsync(HttpClient client, string method, string query,
        string credential, string audience, ECDsa holder)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Prefix + method + query);
        var authorization = "Atproto-Space-Credential " + credential;
        const string parameters = "(\"authorization\" \"atproto-space-audience\");tag=\"atproto-space-credential\"";
        var input = $"\"authorization\": {authorization}\n\"atproto-space-audience\": {audience}\n\"@signature-params\": {parameters}";
        var signature = holder.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.TryAddWithoutValidation("Atproto-Space-Audience", audience);
        request.Headers.TryAddWithoutValidation("Signature-Input", "sig=" + parameters);
        request.Headers.TryAddWithoutValidation("Signature", "sig=:" + Convert.ToBase64String(signature) + ":");
        return await client.SendAsync(request);
    }

    private sealed class FederationTestFactory : TestWebAppFactory
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<PublicMetadataClient>();
                services.AddSingleton(_ => new PublicMetadataClient(new HttpClient(Peer, disposeHandler: false)));
                var worker = services.Single(item => item.ImplementationType == typeof(SpaceNotificationWorker));
                services.Remove(worker);
            });
            return base.CreateHost(builder);
        }
    }

    private sealed class FederationPeer : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _attempts = new();
        public ConcurrentQueue<JsonElement> Callbacks { get; } = new();
        public ConcurrentQueue<string> Challenges { get; } = new();
        public ConcurrentQueue<(JsonElement Body, string ServiceToken)> RemoteNotifications { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/.well-known/did.json")
                return Json(new { id = RemoteDid, service = new[] {
                    new { id = "#atproto_pds", type = "AtprotoPersonalDataServer", serviceEndpoint = "https://authority.example.com" }
                } });

            using var document = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            var body = document.RootElement.Clone();
            var space = body.GetProperty("space").GetString()!;
            if (request.RequestUri.AbsolutePath.EndsWith(".confirmRegistration", StringComparison.Ordinal))
            {
                Challenges.Enqueue(space);
                return Json(new { challenge = body.GetProperty("challenge").GetString() });
            }
            if (request.RequestUri.AbsolutePath.EndsWith(".notifySpaceUpdate", StringComparison.Ordinal))
            {
                Callbacks.Enqueue(body);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            RemoteNotifications.Enqueue((body, request.Headers.Authorization!.Parameter!));
            return new HttpResponseMessage(_attempts.AddOrUpdate(space, 1, (_, attempt) => attempt + 1) == 1
                ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
