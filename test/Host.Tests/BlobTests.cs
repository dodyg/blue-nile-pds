using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using BlueNilePds.Core.CID;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Services;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Sequencer.Db;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PeterO.Cbor;

namespace BlueNilePds.Host.Tests;

public class BlobTests
{
    private static readonly TestWebAppFactory Factory = new();
    private HttpClient Client => Factory.CreateClient();

    private string UniqueHandle() => $"u{Guid.NewGuid():N}"[..10] + ".test";
    private string UniqueEmail() => $"e{Guid.NewGuid():N}"[..12] + "@test.test";

    private async Task<AccountInfo> CreateAccountAsync()
    {
        return await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());
    }

    private static byte[] CreateTestPng() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41,
        0x54, 0x08, 0xD7, 0x63, 0xF8, 0xCF, 0xC0, 0x00,
        0x00, 0x00, 0x02, 0x00, 0x01, 0xE2, 0x21, 0xBC,
        0x33, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
        0x44, 0xAE, 0x42, 0x60, 0x82
    ];

    private async Task<(AccountInfo account, string cid)> UploadBlobAsync(AccountInfo? account = null, HttpClient? uploadClient = null)
    {
        account ??= await CreateAccountAsync();
        var png = CreateTestPng();

        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.uploadBlob")
        {
            Content = new ByteArrayContent(png)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        request.Content.Headers.ContentLength = png.Length;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await (uploadClient ?? Client).SendAsync(request);
        response.EnsureSuccessStatusCode();

        var json = await AuthTestHelper.ReadJsonAsync(response);
        var cid = json.GetProperty("blob").GetProperty("ref").GetProperty("$link").GetString()!;
        return (account, cid);
    }

    private async Task<(AccountInfo account, string cid, string uri)> UploadBlobAndAttachAsync(AccountInfo? existing = null, string? rkey = null)
    {
        var (account, cid) = await UploadBlobAsync(existing);

        var body = new Dictionary<string, object?>
        {
            ["repo"] = account.Did,
            ["collection"] = "app.bsky.feed.post",
            ["record"] = new Dictionary<string, object?>
            {
                ["$type"] = "app.bsky.feed.post",
                ["text"] = "Post with blob",
                ["createdAt"] = DateTime.UtcNow.ToString("o"),
                ["embed"] = new Dictionary<string, object?>
                {
                    ["$type"] = "app.bsky.embed.images",
                    ["images"] = new[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["alt"] = "test",
                            ["image"] = new Dictionary<string, object?>
                            {
                                ["$type"] = "blob",
                                ["ref"] = new Dictionary<string, object?> { ["$link"] = cid },
                                ["mimeType"] = "image/png",
                                ["size"] = CreateTestPng().Length
                            }
                        }
                    }
                }
            }
        };
        if (rkey is not null)
            body["rkey"] = rkey;

        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.createRecord")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await Client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Create record returned {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

        var json = await AuthTestHelper.ReadJsonAsync(response);
        return (account, cid, json.GetProperty("uri").GetString()!);
    }

    [Test]
    public async Task UploadBlob_Succeeds()
    {
        var (_, cid) = await UploadBlobAsync();
        await Assert.That(cid).IsNotNull();
    }

    [Test]
    public async Task UploadBlob_ExceedsLimit_ReturnsError()
    {
        var account = await CreateAccountAsync();
        var largeBlob = new byte[6 * 1024 * 1024];

        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.uploadBlob")
        {
            Content = new ByteArrayContent(largeBlob)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = largeBlob.Length;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsNotEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task GetBlob_ReturnsUploaded()
    {
        var (account, cid, _) = await UploadBlobAndAttachAsync();

        var response = await Client.GetAsync(
            $"/xrpc/com.atproto.sync.getBlob?did={account.Did}&cid={cid}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        await Assert.That(bytes.Length).IsGreaterThan(0);
    }

    [Test]
    public async Task ListBlobs_ReturnsUploaded()
    {
        var (account, _, _) = await UploadBlobAndAttachAsync();

        var response = await Client.GetAsync(
            $"/xrpc/com.atproto.sync.listBlobs?did={account.Did}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var json = await AuthTestHelper.ReadJsonAsync(response);
        var cids = json.GetProperty("cids").EnumerateArray().ToList();
        await Assert.That(cids.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task UploadBlob_NoAuth_ReturnsError()
    {
        var png = CreateTestPng();

        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.uploadBlob")
        {
            Content = new ByteArrayContent(png)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        var response = await Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task UploadBlob_WithImage_Succeeds()
    {
        var (_, cid) = await UploadBlobAsync();
        await Assert.That(cid).IsNotNull();
    }

    private static string GetActorDbPath(string did)
    {
        using var scope = Factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>();
        return provider.GetLocation(did).DbLocation;
    }

    private static async Task<string> GetRecordCidAsync(string dbPath, string uri)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Cid FROM record WHERE Uri = @uri";
        cmd.Parameters.AddWithValue("@uri", uri);
        return await cmd.ExecuteScalarAsync() as string
            ?? throw new InvalidOperationException($"Record index row not found for {uri}");
    }

    private static async Task<byte[]> ReadBlockAsync(string dbPath, string cid)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Content FROM repo_block WHERE Cid = @cid";
        cmd.Parameters.AddWithValue("@cid", cid);
        return await cmd.ExecuteScalarAsync() as byte[]
            ?? throw new InvalidOperationException($"Block {cid} not found");
    }

    [Test]
    public async Task DisabledSpacesKeepExistingPrivateBlobsOutOfPublicSync()
    {
        await using var factory = new TestWebAppFactory(new Dictionary<string, string?>
        {
            ["Config:PDS_SPACES_ENABLED"] = "false",
            ["Config:PDS_ACCEPTING_SPACE_IMPORTS"] = "true"
        });
        using var client = factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        var (_, cid) = await UploadBlobAsync(account, client);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var kem = services.GetRequiredService<ActorKemKeys>();
        await Assert.That(kem.GetPublicKey(account.Did)).IsNull();
        await Assert.That(services.GetServices<IHostedService>().OfType<SpaceNotificationWorker>().Any()).IsFalse();

        using var recommended = new HttpRequestMessage(HttpMethod.Get, "/xrpc/com.atproto.identity.getRecommendedDidCredentials");
        recommended.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        using var credentials = await client.SendAsync(recommended);
        credentials.EnsureSuccessStatusCode();
        var methods = (await AuthTestHelper.ReadJsonAsync(credentials)).GetProperty("verificationMethods");
        await Assert.That(methods.TryGetProperty(SpaceKem.VerificationMethod, out _)).IsFalse();
        await Assert.That(kem.GetPublicKey(account.Did)).IsNull();

        var path = $"at:space/did:example:authority/com.example.forum/private/{account.Did}/app.bsky.feed.post/shared";
        if (!SpaceRecordUri.TryParse(path, out var record))
            throw new InvalidOperationException("Invalid space test URI.");

        var value = JsonSerializer.SerializeToElement(new
        {
            image = new Dictionary<string, object>
            {
                ["$type"] = "blob",
                ["ref"] = new Dictionary<string, string> { ["$link"] = cid },
                ["mimeType"] = "image/png",
                ["size"] = CreateTestPng().Length
            }
        });
        var provider = services.GetRequiredService<ActorRepositoryProvider>();
        await using (var actor = provider.Open(account.Did))
        {
            await actor.Spaces.ApplyWritesAsync(record.Space, [new(record, SpaceWriteAction.Create, value)]);
            await Assert.That(await actor.Spaces.GetBlobAsync(record.Space, Cid.FromString(cid))).IsNotNull();
        }

        using var get = await client.GetAsync($"/xrpc/com.atproto.sync.getBlob?did={account.Did}&cid={cid}");
        await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var list = await client.GetAsync($"/xrpc/com.atproto.sync.listBlobs?did={account.Did}");
        list.EnsureSuccessStatusCode();
        await Assert.That((await AuthTestHelper.ReadJsonAsync(list)).GetProperty("cids").GetArrayLength()).IsEqualTo(0);

        using var spaces = await client.GetAsync("/xrpc/com.atproto.space.listSpaces");
        await Assert.That(spaces.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var import = await client.PostAsync("/xrpc/com.atproto.space.importRepo", null);
        await Assert.That(import.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var membership = await client.PostAsync("/xrpc/com.atproto.memberspace.putMembers", null);
        await Assert.That(membership.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var reserve = await client.PostAsync("/xrpc/com.atproto.server.reserveKemKey", null);
        await Assert.That(reserve.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [NotInParallel]
    public async Task BlobPost_StoresLinkRefAndServesJsonLink()
    {
        var (account, cid, uri) = await UploadBlobAndAttachAsync();
        var rkey = uri.Split('/').Last();

        // Stored record block must use a tag-42 link, not a {"$link": ...} map.
        var dbPath = GetActorDbPath(account.Did);
        var recordCid = await GetRecordCidAsync(dbPath, uri);
        var record = CBORObject.DecodeFromBytes(await ReadBlockAsync(dbPath, recordCid));
        var storedRef = record["embed"]["images"][0]["image"]["ref"];
        await Assert.That(storedRef.IsTagged).IsTrue();
        await Assert.That((long)storedRef.GetAllTags()[0]).IsEqualTo(42L);
        await Assert.That(storedRef.Untag().Type).IsEqualTo(CBORType.ByteString);

        // And the API still renders the atproto JSON form.
        var response = await Client.GetAsync(
            $"/xrpc/com.atproto.repo.getRecord?repo={account.Did}&collection=app.bsky.feed.post&rkey={rkey}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var json = await AuthTestHelper.ReadJsonAsync(response);
        var servedLink = json.GetProperty("value").GetProperty("embed").GetProperty("images")[0]
            .GetProperty("image").GetProperty("ref").GetProperty("$link").GetString();
        await Assert.That(servedLink).IsEqualTo(cid);
    }
    [Test]
    [NotInParallel]
    public async Task SharedBlobIsVisibleOnlyWhilePubliclyReferenced()
    {
        var (account, cid) = await UploadBlobAsync();
        var path = $"at:space/did:example:authority/com.example.forum/private/{account.Did}/app.bsky.feed.post/shared";
        if (!SpaceRecordUri.TryParse(path, out var privateUri) ||
            !SpaceReference.TryParse("at:space/did:example:authority/com.example.forum/other", out var otherSpace))
            throw new InvalidOperationException("Invalid space test URI.");

        using var scope = Factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>();
        using var client = Client;
        var get = $"/xrpc/com.atproto.sync.getBlob?did={account.Did}&cid={cid}";
        var list = $"/xrpc/com.atproto.sync.listBlobs?did={account.Did}";
        var root = $"/xrpc/com.atproto.sync.getLatestCommit?did={account.Did}";
        var publicCommit = await client.GetStringAsync(root);
        var sequencer = Factory.Services.GetRequiredService<IDbContextFactory<SequencerDb>>();
        await using var seqDb = await sequencer.CreateDbContextAsync();
        var sequence = await seqDb.RepoSeqs.Where(row => row.Did == account.Did).CountAsync();
        var cursor = await seqDb.RepoSeqs.MaxAsync(row => row.Seq) - 1;
        var firehose = Factory.Server.CreateWebSocketClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var subscriptionUri = new Uri($"ws://localhost/xrpc/com.atproto.sync.subscribeRepos?cursor={cursor}");
        using var live = await firehose.ConnectAsync(subscriptionUri, timeout.Token);
        using (await ReadFirehoseFrameAsync(live, timeout.Token)) { }

        using (var unattached = await client.GetAsync(get))
            await Assert.That(unattached.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        string privateCid;
        await using (var actor = provider.Open(account.Did))
        {
            var value = JsonSerializer.SerializeToElement(new
            {
                text = "private record",
                image = new Dictionary<string, object>
                {
                    ["$type"] = "blob",
                    ["ref"] = new Dictionary<string, string> { ["$link"] = cid },
                    ["mimeType"] = "image/png",
                    ["size"] = CreateTestPng().Length
                }
            });
            await actor.Spaces.ApplyWritesAsync(privateUri.Space, [new(privateUri, SpaceWriteAction.Create, value)]);
            privateCid = (await actor.Spaces.GetRecordAsync(privateUri))!.Cid;
            await Assert.That(await actor.Spaces.GetBlobAsync(privateUri.Space, Cid.FromString(cid))).IsNotNull();
            await Assert.That(await actor.Spaces.GetBlobAsync(otherSpace, Cid.FromString(cid))).IsNull();
            await Assert.That((await actor.Spaces.ListBlobsAsync(otherSpace, null, 10)).Count).IsEqualTo(0);
        }

        await Assert.That(await client.GetStringAsync(root)).IsEqualTo(publicCommit);
        await Assert.That(await seqDb.RepoSeqs.Where(row => row.Did == account.Did).CountAsync()).IsEqualTo(sequence);
        var publicRecord = $"/xrpc/com.atproto.repo.getRecord?repo={account.Did}&collection=app.bsky.feed.post&rkey=shared";
        using (var absent = await client.GetAsync(publicRecord))
            await Assert.That(absent.IsSuccessStatusCode).IsFalse();

        var proof = await client.GetByteArrayAsync(
            $"/xrpc/com.atproto.sync.getRecord?did={account.Did}&collection=app.bsky.feed.post&rkey=shared");
        await Assert.That(proof.AsSpan().IndexOf(Cid.FromString(privateCid).ToBytes())).IsEqualTo(-1);
        await Assert.That(proof.AsSpan().IndexOf("private record"u8)).IsEqualTo(-1);
        using (var absent = await client.GetAsync(
            $"/xrpc/com.atproto.sync.getBlocks?did={account.Did}&cids={privateCid}"))
            await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        var car = await client.GetByteArrayAsync($"/xrpc/com.atproto.sync.getRepo?did={account.Did}");
        await Assert.That(car.AsSpan().IndexOf(Cid.FromString(privateCid).ToBytes())).IsEqualTo(-1);
        await Assert.That(car.AsSpan().IndexOf("private record"u8)).IsEqualTo(-1);
        using (var publicList = await client.GetAsync(
            $"/xrpc/com.atproto.repo.listRecords?repo={account.Did}&collection=app.bsky.feed.post"))
        {
            publicList.EnsureSuccessStatusCode();
            var json = await AuthTestHelper.ReadJsonAsync(publicList);
            await Assert.That(json.GetProperty("records").GetArrayLength()).IsEqualTo(0);
        }

        using (var description = await client.GetAsync($"/xrpc/com.atproto.repo.describeRepo?repo={account.Did}"))
        {
            description.EnsureSuccessStatusCode();
            var json = await AuthTestHelper.ReadJsonAsync(description);
            await Assert.That(json.GetProperty("collections").EnumerateArray()
                .Any(collection => collection.GetString() == privateUri.Collection)).IsFalse();
        }

        var cache = scope.ServiceProvider.GetRequiredService<WriteSnapshotCache>();
        await Assert.That(cache.GetSnapshot(account.Did, privateUri.Collection, privateUri.Key)).IsNull();

        using (var privateOnly = await client.GetAsync(get))
            await Assert.That(privateOnly.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using (var response = await client.GetAsync(list))
        {
            var json = await AuthTestHelper.ReadJsonAsync(response);
            await Assert.That(json.GetProperty("cids").GetArrayLength()).IsEqualTo(0);
        }

        await UploadBlobAndAttachAsync(account, "shared");
        await AssertFirehoseThroughPublicWriteAsync(live, account.Did, privateCid, privateUri.ToString(), timeout.Token);
        live.Abort();

        using var backfill = await firehose.ConnectAsync(subscriptionUri, timeout.Token);
        await AssertFirehoseThroughPublicWriteAsync(backfill, account.Did, privateCid, privateUri.ToString(), timeout.Token);
        backfill.Abort();

        using (var publiclyShared = await client.GetAsync(get))
            await Assert.That(publiclyShared.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var delete = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.deleteRecord")
        {
            Content = JsonContent.Create(new { repo = account.Did, collection = "app.bsky.feed.post", rkey = "shared" })
        };
        delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        using (var response = await client.SendAsync(delete))
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var gc = Factory.Services.GetRequiredService<BlobGarbageCollectionService>();
        await gc.RunOnceAsync();

        using (var privateAgain = await client.GetAsync(get))
            await Assert.That(privateAgain.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await using var reopened = provider.Open(account.Did);
        await Assert.That(await reopened.Spaces.GetBlobAsync(privateUri.Space, Cid.FromString(cid))).IsNotNull();
        var spaceBlobs = await reopened.Spaces.ListBlobsAsync(privateUri.Space, null, 10);
        await Assert.That(spaceBlobs.Single()).IsEqualTo(cid);
        var bytes = await reopened.Repo.Blob.BlobStore.GetBytesAsync(Cid.FromString(cid));
        await Assert.That(bytes.SequenceEqual(CreateTestPng())).IsTrue();
    }

    private static async Task AssertFirehoseThroughPublicWriteAsync(WebSocket socket, string did, string privateCid,
        string privateUri, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var frame = await ReadFirehoseFrameAsync(socket, cancellationToken);
            var bytes = frame.ToArray();
            await Assert.That(bytes.AsSpan().IndexOf(Cid.FromString(privateCid).ToBytes())).IsEqualTo(-1);
            await Assert.That(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(privateUri))).IsEqualTo(-1);
            await Assert.That(bytes.AsSpan().IndexOf("private record"u8)).IsEqualTo(-1);

            var header = CBORObject.Read(frame);
            if (header["t"].AsString() != "#commit")
                continue;

            var body = CBORObject.Read(frame);
            if (body["repo"].AsString() == did &&
                body["ops"].Values.Any(op => op["path"].AsString() == "app.bsky.feed.post/shared"))
                return;
        }
    }

    private static async Task<MemoryStream> ReadFirehoseFrameAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var frame = new MemoryStream();
        try
        {
            var buffer = new byte[8192];
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                if (result.MessageType != WebSocketMessageType.Binary)
                    throw new InvalidOperationException($"Expected a binary firehose frame, received {result.MessageType}.");

                frame.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            frame.Position = 0;
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    [Test]
    public async Task AnUploadThatIsNotKeptLeavesNoFile()
    {
        using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        var folder = factory.Services.GetRequiredService<ServerEnvironment>().PDS_BLOBSTORE_DISK_TMP_LOCATION!;
        int Files() => Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length;

        var (_, cid) = await UploadBlobAsync(account, client);
        await Assert.That(Files()).IsEqualTo(1);
        await UploadBlobAsync(account, client);
        await Assert.That(Files()).IsEqualTo(1).Because("the same file again needs no second copy");

        using (var mismatched = await UploadAsync("<html></html>"u8.ToArray(), "image/svg+xml"))
            await Assert.That(mismatched.IsSuccessStatusCode).IsFalse();
        await Assert.That(Files()).IsEqualTo(1);

        await using (var actor = factory.Services.GetRequiredService<ActorRepositoryProvider>().Open(account.Did))
            await actor.Repo.Blob.UpdateBlobAsync(Cid.FromString(cid), blob => blob.TakedownRef = "test");
        using (var takenDown = await UploadAsync(CreateTestPng(), "image/png"))
            await Assert.That(await takenDown.Content.ReadAsStringAsync()).Contains("BlobTakedown");
        await Assert.That(Files()).IsEqualTo(1);

        using (var deactivate = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.deactivateAccount") { Content = JsonContent.Create(new { }) })
        {
            deactivate.Headers.Authorization = new("Bearer", account.AccessJwt);
            (await client.SendAsync(deactivate)).EnsureSuccessStatusCode();
        }
        using (var closed = await UploadAsync("a file no record names"u8.ToArray(), "text/plain"))
            await Assert.That(await closed.Content.ReadAsStringAsync()).Contains("AccountDeactivated");
        await Assert.That(Files()).IsEqualTo(1);

        async Task<HttpResponseMessage> UploadAsync(byte[] bytes, string type)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.uploadBlob") { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new(type) } } };
            request.Headers.Authorization = new("Bearer", account.AccessJwt);
            return await client.SendAsync(request);
        }
    }

    [Test]
    public async Task AnUploadThatBreaksOffLeavesNoFile()
    {
        var folder = Directory.CreateTempSubdirectory("bluenile-blob-").FullName;
        try
        {
            var store = new BlueNilePds.Pds.BlobStore.DiskBlobStore("did:plc:test", folder, folder);
            await Assert.That(async () => await store.PutTempAsync(new BrokenStream())).Throws<IOException>();
            await Assert.That(Directory.GetFiles(folder, "*", SearchOption.AllDirectories)).IsEmpty();
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private sealed class BrokenStream() : MemoryStream(new byte[10])
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
            throw new IOException("The connection was lost.");
        }
    }
}
