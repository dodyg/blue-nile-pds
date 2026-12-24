using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BlueNilePds.Host.Tests;

public class SpaceReferencePdsTests
{
    private const string BlueHost = "blue.interop.test";
    private const string RefHost = "reference.interop.test";
    private const string SpaceType = "com.example.forum";
    private const string Collection = "com.example.forum.post";
    private static readonly Lazy<InteropFactory> Factory = new(() =>
    {
        var (pds, relay) = Network();
        return new InteropFactory(pds, relay);
    });

    [Test]
    public async Task ReferenceWriterNotifiesBlueNileAndAcceptsItsSpaceCredential()
    {
        var (pds, relay) = Network();
        using var source = new HttpClient { BaseAddress = pds };
        using var fixture = new HttpClient { BaseAddress = relay };
        using var blue = Factory.Value.CreateClient();
        var authority = await CreateAccountAsync(blue);
        var writer = await CreateAccountAsync(source);
        var space = await CreateSpaceAsync(blue, authority, writer.Did);
        await WriteAsync(source, writer, space, "reference-writer");

        var notice = await FindNoticeAsync(fixture, space);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.space.notifyRepoUpdate");
        request.Headers.TryAddWithoutValidation("Authorization", notice.GetProperty("authorization").GetString());
        request.Content = new StringContent(notice.GetProperty("body").GetString()!, Encoding.UTF8, "application/json");
        using var admitted = await blue.SendAsync(request);
        await EnsureAsync(admitted, "Blue Nile writer admission");

        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var delegation = await DelegationAsync(source, writer, space);
        var credential = await AuthorizeAsync(blue, space, delegation, holder);
        await AssertWriterAsync(blue, space, authority.Did, writer.Did, credential, holder);
        await VerifySnapshotAsync(source, fixture, space, writer.Did, credential, holder, "reference-writer");

        _ = await JsonAsync(blue, "com.atproto.memberspace.removeMembers", authority.AccessJwt,
            new { space, dids = new[] { writer.Did } });
        using var refused = await SendAsync(blue, "com.atproto.space.authorizeSpaceSync", body: JsonContent.Create(new
        {
            space, credentialKey = HolderKey(holder), delegationToken = await DelegationAsync(source, writer, space)
        }));
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await AuthTestHelper.ReadJsonAsync(refused)).GetProperty("error").GetString()).IsEqualTo("SpaceNotFound");

        await VerifyArchiveMoveAsync(blue, source, "did:web:" + RefHost, authority, space);
    }

    [Test]
    public async Task BlueNileWriterFederatesWithReferenceAuthorityAndImportsItsArchives()
    {
        var (pds, relay) = Network();
        using var source = new HttpClient { BaseAddress = pds };
        using var fixture = new HttpClient { BaseAddress = relay };
        using var blue = Factory.Value.CreateClient();
        var authority = await CreateAccountAsync(source);
        var writer = await CreateAccountAsync(blue);
        var space = await CreateSpaceAsync(source, authority, writer.Did);
        var bytes = "private interop blob"u8.ToArray();
        using var uploaded = await SendAsync(blue, "com.atproto.repo.uploadBlob", writer.AccessJwt,
            new ByteArrayContent(bytes) { Headers = { ContentType = new("text/plain") } });
        await EnsureAsync(uploaded, "Blue Nile blob upload");
        var blob = (await AuthTestHelper.ReadJsonAsync(uploaded)).GetProperty("blob");
        await WriteAsync(blue, writer, space, "blue-writer", blob);
        await DispatchAsync(writer.Did);

        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var notify = new { endpoint = new UriBuilder(relay) { Host = "localhost" }.Uri.AbsoluteUri.TrimEnd('/'),
            token = Guid.NewGuid().ToString("N") };
        var credential = await AuthorizeAsync(source, space, await DelegationAsync(blue, writer, space), holder, notify);
        await AssertWriterAsync(source, space, authority.Did, writer.Did, credential, holder);
        var initial = await VerifySnapshotAsync(blue, fixture, space, writer.Did, credential, holder, "blue-writer");

        var cid = blob.GetProperty("ref").GetProperty("$link").GetString()!;
        using (var downloaded = await CredentialAsync(blue, "com.atproto.space.getBlob" + RepoQuery(space, writer.Did) +
            "&cid=" + Escape(cid), credential, writer.Did, holder))
        {
            await EnsureAsync(downloaded, "credentialed private blob read");
            await Assert.That(Convert.ToHexString(await downloaded.Content.ReadAsByteArrayAsync())).IsEqualTo(Convert.ToHexString(bytes));
        }
        using var publicBlob = await blue.GetAsync("/xrpc/com.atproto.sync.getBlob?did=" + Escape(writer.Did) + "&cid=" + Escape(cid));
        await Assert.That(publicBlob.IsSuccessStatusCode).IsFalse();

        await WriteAsync(blue, writer, space, "page-one");
        await WriteAsync(blue, writer, space, "page-two");
        await DispatchAsync(writer.Did);
        await AssertCallbackAsync(fixture, space, writer.Did, notify.token);
        await VerifyOpsAsync(blue, fixture, space, writer.Did, credential, holder, initial);
        _ = await JsonAsync(blue, "com.atproto.space.clearRecords", writer.AccessJwt, new { space, repo = writer.Did });
        using var cleared = await CredentialAsync(blue, "com.atproto.space.listRepoOps" + RepoQuery(space, writer.Did) +
            "&since=" + Escape((await CommitAsync(initial)).Rev), credential, writer.Did, holder,
            (await MacAsync(fixture, writer.Did)).GetProperty("acceptSignature").GetString());
        await EnsureAsync(cleared, "cleared repo history");
        await Assert.That((await AuthTestHelper.ReadJsonAsync(cleared)).GetProperty("ops").GetArrayLength()).IsEqualTo(0);
        await VerifySnapshotAsync(blue, fixture, space, writer.Did, credential, holder, null);

        await VerifyArchiveMoveAsync(source, blue, "did:web:" + BlueHost, authority, space);
    }

    private static async Task VerifyArchiveMoveAsync(HttpClient source, HttpClient destination, string destinationDid,
        AccountInfo authority, string space)
    {
        var sourceJwt = await JsonAsync(source,
            "com.atproto.server.getServiceAuth?aud=" + Escape(destinationDid) + "&lxm=com.atproto.server.createAccount",
            authority.AccessJwt);
        var moved = await JsonAsync(destination, "com.atproto.server.createAccount", sourceJwt.GetProperty("token").GetString(),
            new { did = authority.Did, handle = authority.Handle, email = authority.Email, password = authority.Password });
        var movedJwt = moved.GetProperty("accessJwt").GetString();
        var meta = await DownloadAsync(source, "com.atproto.space.exportSpaceMeta?space=" + Escape(space), authority.AccessJwt);
        var archive = await DownloadAsync(source, "com.atproto.space.getRepo" + RepoQuery(space, authority.Did), authority.AccessJwt);
        using (var importedMeta = await SendAsync(destination, "com.atproto.space.importSpaceMeta", movedJwt, Star(meta)))
            await EnsureAsync(importedMeta, "cross-PDS metadata import");
        using (var importedRepo = await SendAsync(destination, "com.atproto.space.importRepo", movedJwt, Star(archive)))
            await EnsureAsync(importedRepo, "cross-PDS repo import");
        var output = await DownloadAsync(destination, "com.atproto.space.getRepo" + RepoQuery(space, authority.Did), movedJwt);
        var restored = await CommitAsync(output);
        await Assert.That(Convert.ToHexString(restored.Data)).IsEqualTo(Convert.ToHexString((await CommitAsync(archive)).Data));
    }

    private static Task<AccountInfo> CreateAccountAsync(HttpClient client)
    {
        var name = "space" + Guid.NewGuid().ToString("N")[..8];
        return AccountHelper.CreateAccountAsync(client, name + "@test.test", name + ".test");
    }

    private static async Task<string> CreateSpaceAsync(HttpClient client, AccountInfo authority, string writer)
    {
        var created = await JsonAsync(client, "com.atproto.space.createSpace", authority.AccessJwt,
            new { spaceType = SpaceType, policy = new Dictionary<string, object>
                { ["$type"] = AuthorityPolicy.Member, ["publishPolicy"] = true, ["publishMembers"] = true } });
        var space = created.GetProperty("space").GetString()!;
        _ = await JsonAsync(client, "com.atproto.memberspace.putMembers", authority.AccessJwt,
            new { space, members = new[] { new { did = writer, read = true, write = true } } });
        return space;
    }

    private static async Task WriteAsync(HttpClient client, AccountInfo author, string space, string rkey, JsonElement? blob = null)
    {
        var record = new Dictionary<string, object> { ["$type"] = Collection, ["text"] = "interoperability fixture" };
        if (blob is not null)
            record["blob"] = blob.Value;

        _ = await JsonAsync(client, "com.atproto.space.putRecord", author.AccessJwt,
            new { space, repo = author.Did, collection = Collection, rkey, validate = false, record });
    }

    private static async Task DispatchAsync(string did)
    {
        using var scope = Factory.Value.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SpaceFederationService>().DispatchAsync(did, CancellationToken.None);
    }

    private static async Task<string> DelegationAsync(HttpClient client, AccountInfo member, string space) =>
        (await JsonAsync(client, "com.atproto.space.getDelegationToken?space=" + Escape(space), member.AccessJwt))
            .GetProperty("token").GetString()!;

    private static async Task<string> AuthorizeAsync(HttpClient client, string space, string delegation, ECDsa holder, object? notify = null) =>
        (await JsonAsync(client, "com.atproto.space.authorizeSpaceSync", null,
            new { space, credentialKey = HolderKey(holder), delegationToken = delegation, notify })).GetProperty("credential").GetString()!;

    private static async Task AssertWriterAsync(HttpClient client, string space, string authority, string writer, string token, ECDsa holder)
    {
        using var response = await CredentialAsync(client, "com.atproto.space.listWriters?space=" + Escape(space), token, authority, holder);
        await EnsureAsync(response, "listWriters");
        var data = await AuthTestHelper.ReadJsonAsync(response);
        await Assert.That(data.GetProperty("repos").EnumerateArray().Any(row => row.GetProperty("repo").GetString() == writer))
            .IsTrue();
    }

    private static async Task<byte[]> VerifySnapshotAsync(HttpClient writer, HttpClient fixture, string space, string repo, string token,
        ECDsa holder, string? expectedRecord)
    {
        var mac = await MacAsync(fixture, repo);
        using var snapshot = await CredentialAsync(writer, "com.atproto.space.getRepo" + RepoQuery(space, repo), token, repo, holder,
            mac.GetProperty("acceptSignature").GetString());
        await EnsureAsync(snapshot, "credentialed STAR snapshot");
        await Assert.That(snapshot.Content.Headers.ContentType?.MediaType).IsEqualTo(SpaceStar.MediaType);
        var bytes = await snapshot.Content.ReadAsByteArrayAsync();
        using var verified = await fixture.PostAsJsonAsync("/interop/verify", new
        {
            space, repo, keyShare = mac.GetProperty("keyShare").GetString(), snapshot = Convert.ToBase64String(bytes),
            headers = Headers(snapshot)
        });
        await EnsureAsync(verified, "reference SDK STAR and MAC verification");
        var result = await AuthTestHelper.ReadJsonAsync(verified);
        var keys = result.GetProperty("keys");
        if (expectedRecord is null)
            await Assert.That(keys.GetArrayLength()).IsEqualTo(0);
        else
            await Assert.That(keys.EnumerateArray().Any(item => item.GetString() == expectedRecord)).IsTrue();
        return bytes;
    }

    private static async Task VerifyOpsAsync(HttpClient writer, HttpClient fixture, string space, string repo, string token,
        ECDsa holder, byte[] initialSnapshot)
    {
        var initial = await CommitAsync(initialSnapshot);
        var pages = new List<object>();
        var query = RepoQuery(space, repo) + "&limit=1&since=" + Escape(initial.Rev);
        string? cursor = null;
        for (var i = 0; i < 4; i++)
        {
            var mac = await MacAsync(fixture, repo);
            var suffix = cursor is null ? "" : "&cursor=" + Escape(cursor);
            using var response = await CredentialAsync(writer, "com.atproto.space.listRepoOps" + query + suffix, token, repo,
                holder, mac.GetProperty("acceptSignature").GetString());
            await EnsureAsync(response, "credentialed op page");
            var page = await AuthTestHelper.ReadJsonAsync(response);
            pages.Add(new { page, keyShare = mac.GetProperty("keyShare").GetString(), headers = Headers(response) });
            cursor = page.TryGetProperty("cursor", out var next) ? next.GetString() : null;
            if (cursor is null)
                break;
        }

        await Assert.That(cursor).IsNull();
        await Assert.That(pages.Count).IsGreaterThanOrEqualTo(2);
        using var verified = await fixture.PostAsJsonAsync("/interop/ops",
            new { repo, space, snapshot = Convert.ToBase64String(initialSnapshot), pages });
        await EnsureAsync(verified, "reference SDK op replay");
    }

    private static async Task<JsonElement> MacAsync(HttpClient fixture, string repo)
    {
        using var response = await fixture.PostAsJsonAsync("/interop/mac", new { repo });
        await EnsureAsync(response, "MAC encapsulation");
        return await AuthTestHelper.ReadJsonAsync(response);
    }

    private static Dictionary<string, string> Headers(HttpResponseMessage response) =>
        response.Headers.ToDictionary(item => item.Key.ToLowerInvariant(), item => string.Join(", ", item.Value));

    private static async Task AssertCallbackAsync(HttpClient relay, string space, string writer, string token)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            using var response = await relay.GetAsync("/interop/callbacks");
            var list = await AuthTestHelper.ReadJsonAsync(response);
            if (list.EnumerateArray().Any(row => row.GetProperty("space").GetString() == space &&
                row.GetProperty("token").GetString() == token &&
                row.GetProperty("update").TryGetProperty("repo", out var repo) && repo.GetString() == writer))
                return;
            await Task.Delay(200);
        }
        throw new InvalidOperationException("The reference authority did not deliver a writer callback.");
    }

    private static async Task<JsonElement> FindNoticeAsync(HttpClient relay, string space)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            using var response = await relay.GetAsync("/interop/notices");
            var list = await AuthTestHelper.ReadJsonAsync(response);
            foreach (var notice in list.EnumerateArray())
            {
                using var body = JsonDocument.Parse(notice.GetProperty("body").GetString()!);
                if (body.RootElement.GetProperty("space").GetString() == space)
                    return notice.Clone();
            }
            await Task.Delay(200);
        }
        throw new InvalidOperationException("The live reference PDS did not send its queued repo update.");
    }

    private static string HolderKey(ECDsa key) => P256Keys.FormatPublicKey(key.ExportParameters(false).Q);
    private static string Escape(string text) => Uri.EscapeDataString(text);
    private static string RepoQuery(string space, string repo) => "?space=" + Escape(space) + "&repo=" + Escape(repo);
    private static ByteArrayContent Star(byte[] bytes) => new(bytes) { Headers = { ContentType = new(SpaceStar.MediaType) } };

    private static async Task<ComAtproto.Space.DefsCommit> CommitAsync(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return SpaceRepoStar.ReadCommit((await SpaceStar.OpenAsync(stream, bytes.Length, CancellationToken.None)).Metadata);
    }

    private static async Task<byte[]> DownloadAsync(HttpClient client, string method, string? bearer)
    {
        using var response = await SendAsync(client, method, bearer);
        await EnsureAsync(response, method);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static async Task<JsonElement> JsonAsync(HttpClient client, string method, string? bearer, object? value = null)
    {
        using var response = await SendAsync(client, method, bearer, value is null ? null : JsonContent.Create(value));
        await EnsureAsync(response, method);
        var text = await response.Content.ReadAsStringAsync();
        return string.IsNullOrEmpty(text) ? default : JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string? bearer = null, HttpContent? body = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, "/xrpc/" + method) { Content = body };
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> CredentialAsync(HttpClient client, string method, string token,
        string audience, ECDsa holder, string? acceptSignature = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/xrpc/" + method);
        var authorization = "Atproto-Space-Credential " + token;
        const string parameters = "(\"authorization\" \"atproto-space-audience\");tag=\"atproto-space-credential\"";
        var input = $"\"authorization\": {authorization}\n\"atproto-space-audience\": {audience}\n\"@signature-params\": {parameters}";
        var signature = holder.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.TryAddWithoutValidation("Atproto-Space-Audience", audience);
        request.Headers.TryAddWithoutValidation("Signature-Input", "sig=" + parameters);
        request.Headers.TryAddWithoutValidation("Signature", "sig=:" + Convert.ToBase64String(signature) + ":");
        if (acceptSignature is not null)
            request.Headers.TryAddWithoutValidation("Accept-Signature", acceptSignature);
        return await client.SendAsync(request);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(operation + " returned " + response.StatusCode + " " + await response.Content.ReadAsStringAsync());
    }

    private static (Uri Pds, Uri Relay) Network()
    {
        var pds = Environment.GetEnvironmentVariable("BLUENILE_REFERENCE_PDS");
        var relay = Environment.GetEnvironmentVariable("BLUENILE_REFERENCE_RELAY");
        if (pds is null && relay is null)
            Skip.Test("Run the pinned reference PDS fixture to enable live interoperability checks.");
        return (LocalUri(pds), LocalUri(relay));
    }

    private static Uri LocalUri(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsLoopback
        ? uri : throw new InvalidOperationException("Reference fixture URLs must both be configured on loopback.");

    private sealed class InteropFactory(Uri pds, Uri relay) : TestWebAppFactory(new Dictionary<string, string?>
    {
        ["Config:PDS_HOSTNAME"] = BlueHost,
        ["Config:PDS_DID_PLC_URL"] = relay.AbsoluteUri.TrimEnd('/'),
        ["Config:PDS_ACCEPTING_SPACE_IMPORTS"] = "true"
    })
    {
        protected override HttpClient CreateExternalHttpClient() =>
            new(new FixtureTransport(pds, relay)) { Timeout = TimeSpan.FromSeconds(5) };

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<PublicMetadataClient>();
                services.AddTransient(_ => new PublicMetadataClient(CreateExternalHttpClient()));
            });
            return base.CreateHost(builder);
        }
    }

    private sealed class FixtureTransport(Uri pds, Uri relay) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _network = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "open.kickbox.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { disposable = false }) });
            if (uri.Host == RefHost)
                request.RequestUri = new Uri(pds, uri.PathAndQuery);
            else if (uri.Authority != relay.Authority)
                throw new HttpRequestException("Unexpected outbound request in the live reference fixture.");
            return _network.SendAsync(request, ct);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _network.Dispose();
            base.Dispose(disposing);
        }
    }
}
