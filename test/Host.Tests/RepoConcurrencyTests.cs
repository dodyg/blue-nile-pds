using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using BlueNilePds.Core.Repo.Sync;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.Sequencer;
using Microsoft.Extensions.DependencyInjection;
using PeterO.Cbor;

namespace BlueNilePds.Host.Tests;

public class RepoConcurrencyTests
{
    private const string Collection = "app.example.note";
    private static readonly TestWebAppFactory Factory = new();

    [Test]
    public async Task SimultaneousWritesKeepTheRepoWholeAndReachTheFirehoseInOrder()
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var socket = await SubscribeAsync(timeout.Token);

        var uris = await Task.WhenAll(Enumerable.Range(0, 50).Select(async index =>
        {
            using var response = await PostAsync(client, account, "com.atproto.repo.createRecord", new
            {
                repo = account.Did, collection = Collection, validate = false,
                record = new Dictionary<string, object> { ["$type"] = Collection, ["text"] = $"note {index}" }
            });
            response.EnsureSuccessStatusCode();
            return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("uri").GetString()!;
        }));

        foreach (var uri in uris)
        {
            using var proof = await client.GetAsync(
                $"/xrpc/com.atproto.sync.getRecord?did={account.Did}&collection={Collection}&rkey={uri.Split('/')[^1]}");
            await Assert.That(proof.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        CBORObject? previous = null;
        for (var commits = 0; commits < uris.Length;)
        {
            var (type, body) = await ReadFrameAsync(socket, timeout.Token);
            if (type != "#commit" || body["repo"].AsString() != account.Did || body["ops"].Values.All(op => !op["path"].AsString().StartsWith(Collection)))
                continue;

            if (previous is not null)
                await Assert.That(body["prev"]).IsEqualTo(previous);
            previous = body["commit"];
            commits++;
        }

        using var delete = await PostAsync(client, account, "com.atproto.repo.deleteRecord",
            new { repo = account.Did, collection = Collection, rkey = uris[0].Split('/')[^1] });
        await Assert.That(delete.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task SimultaneousFirstPutsAllSucceed()
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        for (var round = 0; round < 5; round++)
        {
            var rkey = $"note{round}";
            var cids = await Task.WhenAll(Enumerable.Range(0, 6).Select(async index =>
            {
                using var response = await PostAsync(client, account, "com.atproto.repo.putRecord", new
                {
                    repo = account.Did, collection = Collection, rkey, validate = false,
                    record = new Dictionary<string, object> { ["$type"] = Collection, ["text"] = $"note {index}" }
                });
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                return (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("cid").GetString()!;
            }));

            using var kept = await client.GetAsync($"/xrpc/com.atproto.repo.getRecord?repo={account.Did}&collection={Collection}&rkey={rkey}");
            await Assert.That(cids).Contains((await AuthTestHelper.ReadJsonAsync(kept)).GetProperty("cid").GetString()!);
        }
    }

    [Test]
    public async Task ChangingAHandleSendsAnIdentityEvent()
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var socket = await SubscribeAsync(timeout.Token);

        var handle = $"n{Guid.NewGuid():N}"[..12] + ".test";
        using var updated = await PostAsync(client, account, "com.atproto.identity.updateHandle", new { handle });
        updated.EnsureSuccessStatusCode();

        while (true)
        {
            var (type, body) = await ReadFrameAsync(socket, timeout.Token);
            if (type != "#identity" || body["did"].AsString() != account.Did || body["handle"].AsString() != handle)
                continue;

            await Assert.That(body["seq"].AsInt32()).IsGreaterThan(0);
            await Assert.That(DateTime.TryParse(body["time"].AsString(), out _)).IsTrue();
            return;
        }
    }

    [Test]
    public async Task ActivatingAnAccountTellsWhereItsRepoStands()
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        using (var deactivated = await PostAsync(client, account, "com.atproto.server.deactivateAccount", new { }))
            deactivated.EnsureSuccessStatusCode();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var socket = await SubscribeAsync(timeout.Token);
        using (var activated = await PostAsync(client, account, "com.atproto.server.activateAccount", new { }))
            activated.EnsureSuccessStatusCode();
        using var latest = await client.GetAsync("/xrpc/com.atproto.sync.getLatestCommit?did=" + account.Did);
        var commit = await AuthTestHelper.ReadJsonAsync(latest);

        var types = new List<string?>();
        while (true)
        {
            var (type, body) = await ReadFrameAsync(socket, timeout.Token);
            if (body.ContainsKey("did") && body["did"].AsString() == account.Did)
                types.Add(type);
            if (type != "#sync" || body["did"].AsString() != account.Did)
                continue;

            await Assert.That(string.Join(' ', types)).IsEqualTo("#account #identity #sync");
            await Assert.That(body["rev"].AsString()).IsEqualTo(commit.GetProperty("rev").GetString());
            await Assert.That(body["seq"].AsInt32()).IsGreaterThan(0);
            var (header, blocks) = Consumer.ParseCar(body["blocks"].GetByteString());
            await Consumer.VerifyIncomingCarBlocksAsync(blocks);
            await Assert.That(header.Roots.Single().ToString()).IsEqualTo(commit.GetProperty("cid").GetString());
            await Assert.That(blocks.Single().Cid.ToString()).IsEqualTo(commit.GetProperty("cid").GetString());
            return;
        }
    }

    private static async Task<WebSocket> SubscribeAsync(CancellationToken ct)
    {
        int cursor;
        await using (var scope = Factory.Services.CreateAsyncScope())
            cursor = await scope.ServiceProvider.GetRequiredService<SequencerRepository>().CurrentAsync() ?? 0;
        return await Factory.Server.CreateWebSocketClient().ConnectAsync(
            new Uri($"ws://localhost/xrpc/com.atproto.sync.subscribeRepos?cursor={cursor}"), ct);
    }

    private static async Task<(string? Type, CBORObject Body)> ReadFrameAsync(WebSocket socket, CancellationToken ct)
    {
        using var frame = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            frame.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        frame.Position = 0;
        var type = CBORObject.Read(frame)["t"].AsString();
        return (type, CBORObject.Read(frame));
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, AccountInfo account, string method, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/" + method) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        return await client.SendAsync(request);
    }
}
