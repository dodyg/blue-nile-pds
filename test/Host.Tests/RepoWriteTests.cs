using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.ActorStore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueNilePds.Host.Tests;

public class RepoWriteTests
{
    private const string Note = "app.example.note";
    private static readonly TestWebAppFactory Factory = Start();

    // Tests that start together would otherwise each start a server, with locks of its own.
    private static TestWebAppFactory Start()
    {
        var factory = new TestWebAppFactory();
        _ = factory.Server;
        return factory;
    }

    [Test]
    public async Task CreatingARecordReturnsTheRecordsCid()
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        var (_, made) = await PostAsync(client, account, "com.atproto.repo.createRecord", new { repo = account.Did, collection = Note, rkey = "one", validate = false, record = Record("x") });
        var read = await client.GetFromJsonAsync<JsonElement>($"/xrpc/com.atproto.repo.getRecord?repo={account.Did}&collection={Note}&rkey=one");
        await Assert.That(made.GetProperty("cid").GetString()).IsEqualTo(read.GetProperty("cid").GetString());
        await Assert.That(made.GetProperty("cid").GetString()).IsNotEqualTo(made.GetProperty("commit").GetProperty("cid").GetString());
    }

    [Test]
    public async Task ChangingARecordKeepsAnotherWithTheSameContent()
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        foreach (var rkey in new[] { "one", "two", "three" })
            await PostAsync(client, account, "com.atproto.repo.createRecord", new { repo = account.Did, collection = Note, rkey, validate = false, record = Record(rkey == "three" ? "other" : "same") });

        await Assert.That((await PostAsync(client, account, "com.atproto.repo.putRecord",
            new { repo = account.Did, collection = Note, rkey = "one", validate = false, record = Record("changed") })).Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await ReadTextAsync("two")).IsEqualTo("same");

        // Two that take each other's content in one commit.
        object Update(string rkey, string text) => new Dictionary<string, object> { ["$type"] = "com.atproto.repo.applyWrites#update", ["collection"] = Note, ["rkey"] = rkey, ["value"] = Record(text) };
        await Assert.That((await PostAsync(client, account, "com.atproto.repo.applyWrites",
            new { repo = account.Did, validate = false, writes = new[] { Update("two", "other"), Update("three", "same") } })).Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await ReadTextAsync("two")).IsEqualTo("other");
        await Assert.That(await ReadTextAsync("three")).IsEqualTo("same");

        async Task<string?> ReadTextAsync(string rkey)
        {
            using var read = await client.GetAsync($"/xrpc/com.atproto.repo.getRecord?repo={account.Did}&collection={Note}&rkey={rkey}");
            await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
            return (await AuthTestHelper.ReadJsonAsync(read)).GetProperty("value").GetProperty("text").GetString();
        }
    }

    [Test]
    public async Task ASwapFailsWhenTheRecordChangedOrIsGone()
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        Task<(HttpStatusCode Status, JsonElement Body)> PutAsync(string text, string? swapRecord = null) => PostAsync(client, account, "com.atproto.repo.putRecord",
            Without(new { repo = account.Did, collection = Note, rkey = "one", validate = false, record = Record(text), swapRecord }, swapRecord));

        var first = (await PutAsync("x")).Body.GetProperty("cid").GetString()!;
        var second = (await PutAsync("y", first)).Body.GetProperty("cid").GetString()!;
        await Assert.That((await PutAsync("z", first)).Body.GetProperty("error").GetString()).IsEqualTo("InvalidSwap");

        await PostAsync(client, account, "com.atproto.repo.deleteRecord", new { repo = account.Did, collection = Note, rkey = "one" });
        var (status, body) = await PutAsync("z", second);
        await Assert.That(status).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(body.GetProperty("error").GetString()).IsEqualTo("InvalidSwap");
        using var read = await client.GetAsync($"/xrpc/com.atproto.repo.getRecord?repo={account.Did}&collection={Note}&rkey=one");
        await Assert.That(read.IsSuccessStatusCode).IsFalse();
    }

    [Test]
    [Arguments("com.atproto.repo.createRecord")]
    [Arguments("com.atproto.repo.putRecord")]
    [Arguments("africa.bsky.setAccountProfile")]
    public async Task AWriteThatWaitedIsRefusedOnceTheAccountIsClosed(string method)
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        object body = new { repo = account.Did, collection = Note, rkey = "one", validate = false, record = Record("late") };
        if (method == "africa.bsky.setAccountProfile")
            body = new { location = "here" };

        Task<(HttpStatusCode Status, JsonElement Body)> write;
        using (await Factory.Services.GetRequiredService<ActorRepositoryProvider>().LockRepoAsync(account.Did))
        {
            write = PostAsync(client, account, method, body);
            await Task.Delay(1500);
            using var scope = Factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AccountRepository>().DeactivateAccountAsync(account.Did, null);
        }
        await Assert.That((int)(await write).Status).IsBetween(400, 403);
    }

    [Test]
    public async Task ASpaceWriteThatWaitedIsRefusedOnceTheAccountIsClosed()
    {
        using var client = Factory.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(client);
        var (created, _) = await PostAsync(client, account, "com.atproto.space.createSpace",
            new { spaceType = "com.example.forum", skey = "one", policy = new Dictionary<string, object> { ["$type"] = "com.atproto.personalspace.policy" } });
        await Assert.That(created).IsEqualTo(HttpStatusCode.OK);
        var space = $"at:space/{account.Did}/com.example.forum/one";
        Task<(HttpStatusCode Status, JsonElement Body)> WriteAsync() =>
            PostAsync(client, account, "com.atproto.space.createRecord", new { space, repo = account.Did, collection = Note, record = Record("late") });
        await Assert.That((await WriteAsync()).Status).IsEqualTo(HttpStatusCode.OK);

        Task<(HttpStatusCode Status, JsonElement Body)> write, clear;
        using (var scope = Factory.Services.CreateScope())
        {
            var location = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().GetLocation(account.Did).DbLocation;
            await using var holder = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={location}");
            await holder.OpenAsync();
            await using var transaction = await holder.BeginTransactionAsync();
            write = WriteAsync();
            clear = PostAsync(client, account, "com.atproto.space.clearRecords", new { space, repo = account.Did });
            await Task.Delay(1500);
            await scope.ServiceProvider.GetRequiredService<AccountRepository>().DeactivateAccountAsync(account.Did, null);
        }
        await Assert.That((await write).Body.GetProperty("error").GetString()).IsEqualTo("AccountDeactivated");
        await Assert.That((await clear).Body.GetProperty("error").GetString()).IsEqualTo("AccountDeactivated");
    }

    private static Dictionary<string, object> Record(string text) => new() { ["$type"] = Note, ["text"] = text };

    private static JsonElement Without(object body, string? swapRecord)
    {
        var node = JsonSerializer.SerializeToNode(body)!.AsObject();
        if (swapRecord is null)
            node.Remove("swapRecord");
        return JsonSerializer.SerializeToElement(node);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, AccountInfo account, string method, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/" + method) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await AuthTestHelper.ReadJsonAsync(response));
    }
}
