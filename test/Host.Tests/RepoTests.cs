using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Repo;
using BlueNilePds.Core.Repo.MST;
using BlueNilePds.Core.Repo.Sync;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PeterO.Cbor;

namespace BlueNilePds.Host.Tests;

public class RepoTests
{
    private static readonly TestWebAppFactory Factory = new();
    private HttpClient Client => Factory.CreateClient();

    [Test]
    public async Task AnExportedRepoCanBeImportedBack()
    {
        using var client = Factory.CreateClient();
        var (account, other) = (await AccountHelper.CreateAccountAsync(client), await AccountHelper.CreateAccountAsync(client));
        using var uploaded = await SendAsync(client, account, "com.atproto.repo.uploadBlob", Bytes("an attachment"u8.ToArray(), "text/plain"));
        var blob = (await AuthTestHelper.ReadJsonAsync(uploaded)).GetProperty("blob");
        var blobCid = blob.GetProperty("ref").GetProperty("$link").GetString();
        await PutAsync("kept", "first", blob);
        for (var index = 0; index < 60; index++)
            await PutAsync($"many{index}", $"text {index}", null);
        var archive = await ExportAsync(account);

        await PutAsync("kept", "second", null);
        await PutAsync("later", "text", null);
        using (var deleted = await SendAsync(client, account, "com.atproto.repo.deleteRecord", JsonContent.Create(new { repo = account.Did, collection = Note, rkey = "many7" })))
            deleted.EnsureSuccessStatusCode();

        using (var active = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes(archive, "application/vnd.ipld.car")))
            await Assert.That(await active.Content.ReadAsStringAsync()).Contains("Deactivate the account");
        await SetActiveAsync(false);
        using (var foreign = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes(await ExportAsync(other), "application/vnd.ipld.car")))
            await Assert.That(foreign.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using (var broken = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes(archive[..^5], "application/vnd.ipld.car")))
            await Assert.That(broken.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        foreach (var rev in new[] { TID.FromTime(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds() * 1000, 0).Str, "not-a-rev", "zzzzzzzzzzzzz" })
        {
            using var early = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes(await WithRevAsync(archive, rev), "application/vnd.ipld.car"));
            await Assert.That(await early.Content.ReadAsStringAsync()).Contains("rev must be a TID");
        }
        foreach (var (status, refusal) in new[] { ("takendown", "AccountTakenDown"), ("suspended", "AccountSuspended") })
        {
            await SetClosedAsync(status, true);
            using var closed = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes(archive, "application/vnd.ipld.car"));
            await Assert.That(await closed.Content.ReadAsStringAsync()).Contains(refusal);
            await SetClosedAsync(status, false);
        }
        await SetActiveAsync(true);
        await Assert.That(await TextAsync("kept")).IsEqualTo("second");
        await SetActiveAsync(false);

        // A host that has never seen the file takes it while the account is still closed, and no other.
        using (var scope = Factory.Services.CreateScope())
        await using (var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(account.Did))
            await actor.Repo.Blob.Db.Blobs.Where(row => row.Cid == blobCid).ExecuteDeleteAsync();

        using (var imported = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes(archive, "application/vnd.ipld.car")))
            await Assert.That(imported.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await imported.Content.ReadAsStringAsync());
        using (var unnamed = await SendAsync(client, account, "com.atproto.repo.uploadBlob", Bytes("another file"u8.ToArray(), "text/plain")))
            await Assert.That(await unnamed.Content.ReadAsStringAsync()).Contains("AccountDeactivated");
        using (var named = await SendAsync(client, account, "com.atproto.repo.uploadBlob", Bytes("an attachment"u8.ToArray(), "text/plain")))
            await Assert.That(named.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await named.Content.ReadAsStringAsync());
        await SetActiveAsync(true);
        await Assert.That(await TextAsync("kept")).IsEqualTo("first");
        await Assert.That(await TextAsync("many7")).IsEqualTo("text 7");
        await Assert.That(await TextAsync("later")).IsNull();
        using (var file = await client.GetAsync($"/xrpc/com.atproto.sync.getBlob?did={account.Did}&cid={blobCid}"))
            await Assert.That(await file.Content.ReadAsStringAsync()).IsEqualTo("an attachment");

        // The repo goes on from there.
        await Assert.That(Convert.ToHexString(await ExportAsync(account))).IsEqualTo(Convert.ToHexString(archive));
        await PutAsync("after", "text", null);
        using var proof = await client.GetAsync($"/xrpc/com.atproto.sync.getRecord?did={account.Did}&collection={Note}&rkey=after");
        await Assert.That(proof.StatusCode).IsEqualTo(HttpStatusCode.OK);

        async Task SetActiveAsync(bool active)
        {
            var method = "com.atproto.server.deactivateAccount";
            if (active)
                method = "com.atproto.server.activateAccount";
            using var response = await SendAsync(client, account, method, JsonContent.Create(new { }));
            response.EnsureSuccessStatusCode();
        }

        async Task SetClosedAsync(string status, bool closed)
        {
            using var scope = Factory.Services.CreateScope();
            var accounts = scope.ServiceProvider.GetRequiredService<AccountStore>();
            if (status == "takendown" && closed)
                await accounts.UpdateTakedownRefAsync(account.Did, "test");
            else if (status == "takendown")
                await accounts.UpdateTakedownRefAsync(account.Did, null);
            else if (closed)
                await accounts.SuspendAccountAsync(account.Did);
            else
                await accounts.UnsuspendAccountAsync(account.Did);
        }

        async Task PutAsync(string rkey, string text, JsonElement? attachment)
        {
            var record = new Dictionary<string, object> { ["$type"] = Note, ["text"] = text };
            if (attachment is { } file)
                record["file"] = file;
            using var response = await SendAsync(client, account, "com.atproto.repo.putRecord", JsonContent.Create(new { repo = account.Did, collection = Note, rkey, validate = false, record }));
            response.EnsureSuccessStatusCode();
        }

        async Task<string?> TextAsync(string rkey)
        {
            using var response = await client.GetAsync($"/xrpc/com.atproto.repo.getRecord?repo={account.Did}&collection={Note}&rkey={rkey}");
            if (!response.IsSuccessStatusCode)
                return null;
            return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("value").GetProperty("text").GetString();
        }

        async Task<byte[]> ExportAsync(AccountInfo owner)
        {
            using var response = await client.GetAsync("/xrpc/com.atproto.sync.getRepo?did=" + owner.Did);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync();
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task AnImportedTreeThatPointsAtANodeTwiceIsRefused(CancellationToken cancellationToken)
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        var archive = await client.GetByteArrayAsync("/xrpc/com.atproto.sync.getRepo?did=" + account.Did, cancellationToken);
        using (var deactivated = await SendAsync(client, account, "com.atproto.server.deactivateAccount", JsonContent.Create(new { })))
            deactivated.EnsureSuccessStatusCode();

        var map = new BlockMap();
        var empty = CborBlock.Encode(new NodeData { Entries = [] });
        map.Set(empty.Cid, empty.Bytes);
        var key = Enumerable.Range(0, 1000).Select(index => Encoding.ASCII.GetBytes($"{Note}/{index}")).First(key => BlueNilePds.Core.Repo.MST.Util.LeadingZerosOnHash(key) > 0);
        var root = CborBlock.Encode(new NodeData { Left = empty.Cid, Entries = [new TreeEntry { Key = key, Value = empty.Cid, Tree = empty.Cid }] });
        map.Set(root.Cid, root.Bytes);
        var changed = await WithCommitAsync(archive, "data", root.Cid.ToCBORObject(), map);
        using var refused = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes(changed, "application/vnd.ipld.car"));
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await refused.Content.ReadAsStringAsync(cancellationToken)).Contains("more than once");
    }

    [Test]
    public async Task AnImportMayBeAsLargeAsConfigured()
    {
        using var factory = new BodyLimitFactory();
        using var client = factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        using (var deactivated = await SendAsync(client, account, "com.atproto.server.deactivateAccount", JsonContent.Create(new { })))
            deactivated.EnsureSuccessStatusCode();
        factory.MaxRequestBodySize = 30_000_000;
        using var refused = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes([1], "application/vnd.ipld.car"));
        await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("Invalid CAR file");
        await Assert.That(factory.MaxRequestBodySize).IsEqualTo(40_000_000);
        using var tooLarge = await SendAsync(client, account, "com.atproto.repo.importRepo", Bytes(new byte[40_000_001], "application/vnd.ipld.car"));
        await Assert.That(await tooLarge.Content.ReadAsStringAsync()).Contains("exceeds maximum size");
    }

    /// <summary>The test server has no limit on a body, so this stands in for Kestrel's.</summary>
    private sealed class BodyLimitFactory() : TestWebAppFactory(new Dictionary<string, string?> { ["Config:PDS_MAX_REPO_IMPORT_SIZE"] = "40000000" }), IStartupFilter, IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(this));
            return base.CreateHost(builder);
        }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, rest) =>
            {
                context.Features.Set<IHttpMaxRequestBodySizeFeature>(this);
                return rest(context);
            });
            next(app);
        };
    }

    private const string Note = "app.example.note";

    private static Task<byte[]> WithRevAsync(byte[] archive, string rev) => WithCommitAsync(archive, "rev", CBORObject.FromObject(rev), new BlockMap());

    private static async Task<byte[]> WithCommitAsync(byte[] archive, string field, CBORObject value, BlockMap map)
    {
        var (header, blocks) = Consumer.ParseCar(archive);
        foreach (var block in blocks)
            map.Set(block.Cid, block.Bytes);
        var commit = CBORObject.DecodeFromBytes(map.Get(header.Roots[0])!);
        commit[field] = value;
        var changed = CborBlock.Encode(commit);
        map.Set(changed.Cid, changed.Bytes);
        return await BlueNilePds.Core.Repo.Util.BlocksToCarFileAsync(changed.Cid, map);
    }

    private static ByteArrayContent Bytes(byte[] bytes, string type) => new(bytes) { Headers = { ContentType = new(type) } };

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, AccountInfo account, string method, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/" + method) { Content = content };
        request.Headers.Authorization = new("Bearer", account.AccessJwt);
        return await client.SendAsync(request);
    }

    [Test]
    public async Task GetRecord_RouteExists()
    {
        var response = await Client.GetAsync("/xrpc/com.atproto.repo.getRecord?repo=did:plc:test&collection=app.bsky.feed.post&rkey=test");
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task GetRecord_MissingRepo_ReturnsError()
    {
        var response = await Client.GetAsync("/xrpc/com.atproto.repo.getRecord?collection=app.bsky.feed.post&rkey=test");
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task ListRecords_RouteExists()
    {
        var response = await Client.GetAsync("/xrpc/com.atproto.repo.listRecords?repo=did:plc:test&collection=app.bsky.feed.post");
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task ListRecords_MissingParams_ReturnsError()
    {
        var response = await Client.GetAsync("/xrpc/com.atproto.repo.listRecords?repo=did:plc:test");
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task DescribeRepo_RouteExists()
    {
        var response = await Client.GetAsync("/xrpc/com.atproto.repo.describeRepo?repo=did:plc:test");
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task DescribeRepo_MissingRepo_ReturnsError()
    {
        var response = await Client.GetAsync("/xrpc/com.atproto.repo.describeRepo");
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task CreateRecord_NoAuth_ReturnsAuthError()
    {
        var response = await Client.PostAsync("/xrpc/com.atproto.repo.createRecord", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task PutRecord_NoAuth_ReturnsAuthError()
    {
        var response = await Client.PostAsync("/xrpc/com.atproto.repo.putRecord", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task DeleteRecord_NoAuth_ReturnsAuthError()
    {
        var response = await Client.PostAsync("/xrpc/com.atproto.repo.deleteRecord", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task ApplyWrites_NoAuth_ReturnsAuthError()
    {
        var response = await Client.PostAsync("/xrpc/com.atproto.repo.applyWrites", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task UploadBlob_NoAuth_ReturnsAuthError()
    {
        var response = await Client.PostAsync("/xrpc/com.atproto.repo.uploadBlob", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task CreateRecord_WithValidToken_ReturnsNonAuthError()
    {
        var token = AuthTestHelper.CreateAccessToken();
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.createRecord");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        var response = await Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task PutRecord_WithValidToken_ReturnsNonAuthError()
    {
        var token = AuthTestHelper.CreateAccessToken();
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.putRecord");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        var response = await Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task DeleteRecord_WithValidToken_ReturnsNonAuthError()
    {
        var token = AuthTestHelper.CreateAccessToken();
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.deleteRecord");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        var response = await Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task ApplyWrites_WithValidToken_ReturnsNonAuthError()
    {
        var token = AuthTestHelper.CreateAccessToken();
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.applyWrites");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        var response = await Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task UploadBlob_WithValidToken_ReturnsNonAuthError()
    {
        var token = AuthTestHelper.CreateAccessToken();
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.uploadBlob");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var response = await Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.Unauthorized);
    }
}
