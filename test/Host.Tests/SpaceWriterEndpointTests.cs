using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.Extensions.DependencyInjection;

namespace BlueNilePds.Host.Tests;

public class SpaceWriterEndpointTests
{
    private static readonly TestWebAppFactory Factory = new();
    private const string Prefix = "/xrpc/com.atproto.space.";
    private const string SpaceType = "com.example.forum";
    private const string Collection = "com.example.forum.post";

    [Test]
    public async Task WriterPagesBatchOpsWithNullableCidsAndRecoversFromClearUsingStar()
    {
        using var client = Factory.CreateClient();
        var owner = await AccountHelper.CreateAccountAsync(client);
        var space = Reference(owner);
        var target = new { space, repo = owner.Did };
        var record = Value("initial");
        using var missing = await PostAsync(client, owner, "createRecord", new { space, repo = owner.Did, collection = Collection, rkey = "a", record });
        await ErrorAsync(missing, "SpaceNotFound");
        await CreateSpaceAsync(client, owner, new Dictionary<string, object>
            { ["$type"] = AuthorityPolicy.Member, ["publishPolicy"] = true });

        var batch = new[]
        {
            Operation("create", "a", Value("initial")),
            Operation("update", "a", Value("replacement")),
            Operation("create", "b", Value("retained")),
            Operation("delete", "a", null)
        };
        using var applied = await PostAsync(client, owner, "applyWrites", new { space, repo = owner.Did, writes = batch });
        applied.EnsureSuccessStatusCode();
        var results = (await AuthTestHelper.ReadJsonAsync(applied)).GetProperty("results");
        var firstCid = results[0].GetProperty("cid").GetString();
        var updatedCid = results[1].GetProperty("cid").GetString();

        var query = Query(space, owner.Did);
        using var first = await ReadAsync(client, owner, "listRepoOps", query + "&limit=2");
        first.EnsureSuccessStatusCode();
        var firstPage = await AuthTestHelper.ReadJsonAsync(first);
        var cursor = firstPage.GetProperty("cursor").GetString()!;
        var firstOps = firstPage.GetProperty("ops");
        // The first operation is policy publication. The batch create is already superseded.
        await Assert.That(firstOps[1].GetProperty("cid").GetString()).IsEqualTo(firstCid);
        await Assert.That(firstOps[1].GetProperty("prev").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(firstOps[1].TryGetProperty("value", out _)).IsFalse();
        await Assert.That(cursor).EndsWith("/0");

        using var put = await PostAsync(client, owner, "putRecord", new
            { space, repo = owner.Did, collection = Collection, rkey = "c", record = Value("added between pages") });
        put.EnsureSuccessStatusCode();

        using var second = await ReadAsync(client, owner, "listRepoOps", query + "&cursor=" + Uri.EscapeDataString(cursor));
        second.EnsureSuccessStatusCode();
        var finalPage = await AuthTestHelper.ReadJsonAsync(second);
        var tail = finalPage.GetProperty("ops");
        await Assert.That(tail.GetArrayLength()).IsEqualTo(4);
        await Assert.That(tail[0].GetProperty("prev").GetString()).IsEqualTo(firstCid);
        await Assert.That(tail[0].GetProperty("cid").GetString()).IsEqualTo(updatedCid);
        await Assert.That(tail[2].GetProperty("cid").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(tail[2].GetProperty("prev").GetString()).IsEqualTo(updatedCid);
        await Assert.That(tail[1].GetProperty("value").GetProperty("text").GetString()).IsEqualTo("retained");

        using var list = await ReadAsync(client, owner, "listRecords", query + "&limit=1&excludeValues=true&collection=" + Collection);
        list.EnsureSuccessStatusCode();
        var page = await AuthTestHelper.ReadJsonAsync(list);
        await Assert.That(page.GetProperty("records")[0].TryGetProperty("value", out _)).IsFalse();
        var recordCursor = page.GetProperty("cursor").GetString()!;
        using var next = await ReadAsync(client, owner, "listRecords", query + "&limit=1&cursor=" + Uri.EscapeDataString(recordCursor) + "&collection=" + Collection);
        next.EnsureSuccessStatusCode();
        await Assert.That((await AuthTestHelper.ReadJsonAsync(next)).GetProperty("records")[0].GetProperty("rkey").GetString()).IsEqualTo("c");

        using var cleared = await PostAsync(client, owner, "clearRecords", target);
        cleared.EnsureSuccessStatusCode();
        using var opsAfterClear = await ReadAsync(client, owner, "listRepoOps", query + "&cursor=" + Uri.EscapeDataString(cursor));
        opsAfterClear.EnsureSuccessStatusCode();
        var clearedPage = await AuthTestHelper.ReadJsonAsync(opsAfterClear);
        await Assert.That(clearedPage.GetProperty("ops").GetArrayLength()).IsEqualTo(0);
        await Assert.That(clearedPage.GetProperty("commit").GetProperty("rev").GetString())
            .IsNotEqualTo(finalPage.GetProperty("commit").GetProperty("rev").GetString());

        using var snapshot = await ReadAsync(client, owner, "getRepo", query);
        snapshot.EnsureSuccessStatusCode();
        await Assert.That(snapshot.Content.Headers.ContentType?.MediaType).IsEqualTo(SpaceRepoStar.MediaType);
        var bytes = await snapshot.Content.ReadAsByteArrayAsync();
        await Assert.That(Convert.ToHexString(bytes[..4])).IsEqualTo("2A6C0100");
        var archive = Encoding.UTF8.GetString(bytes);
        await Assert.That(archive).Contains(SpaceWriterRepository.PolicyCollection + "/self");
        await Assert.That(archive.Contains("added between pages", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task CrossAccountSyncRequiresTheBoundHolderAudienceMacAndAnUnrevokedCredential()
    {
        using var client = Factory.CreateClient();
        var owner = await AccountHelper.CreateAccountAsync(client);
        var other = await AccountHelper.CreateAccountAsync(client);
        var space = Reference(owner);
        await CreateSpaceAsync(client, owner, new Dictionary<string, object>
            { ["$type"] = AuthorityPolicy.Member, ["publicRead"] = true });
        using var written = await PostAsync(client, owner, "putRecord", new
            { space, repo = owner.Did, collection = Collection, rkey = "a", record = Value("private") });
        written.EnsureSuccessStatusCode();

        var query = Query(space, owner.Did);
        using var unrelated = await ReadAsync(client, other, "getLatestCommit", query);
        await ErrorAsync(unrelated, "RepoNotFound");
        using var unauthenticated = await ReadAsync(client, null, "getLatestCommit", query);
        await Assert.That(unauthenticated.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        using var holder = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credentialKey = P256Keys.FormatPublicKey(holder.ExportParameters(false).Q);
        using var issued = await PostAsync(client, null, "authorizeSpaceSync", new { space, credentialKey });
        issued.EnsureSuccessStatusCode();
        var token = (await AuthTestHelper.ReadJsonAsync(issued)).GetProperty("credential").GetString()!;
        using var ephemeral = SpaceKem.CreateKey();
        var keyShare = SpaceKem.GetPublicKey(ephemeral);
        var commitMac = $"sig=(\"atproto-space-commit\";sf);keyid=\"{keyShare}\";tag=\"atproto-space-commit\"";
        var recordMac = $"sig=(\"atproto-space-record\";sf);keyid=\"{keyShare}\";tag=\"atproto-space-record\"";

        using var wrongAudience = await CredentialReadAsync(client, "getRepo", query, token, other.Did, holder, commitMac);
        await ErrorAsync(wrongAudience, "BadSpaceAudience");
        using var noMac = await CredentialReadAsync(client, "getRepo", query, token, owner.Did, holder, null);
        await ErrorAsync(noMac, "InvalidSpaceMac");

        using var record = await CredentialReadAsync(client, "getRecord", query + "&collection=" + Collection + "&rkey=a",
            token, owner.Did, holder, recordMac);
        record.EnsureSuccessStatusCode();
        await Assert.That(record.Headers.Contains("atproto-space-record")).IsTrue();
        using var snapshot = await CredentialReadAsync(client, "getRepo", query, token, owner.Did, holder, commitMac);
        snapshot.EnsureSuccessStatusCode();
        await Assert.That(snapshot.Content.Headers.ContentType?.MediaType).IsEqualTo(SpaceRepoStar.MediaType);
        await Assert.That(snapshot.Headers.Contains("atproto-space-commit")).IsTrue();
        await Assert.That(snapshot.Headers.Contains("signature")).IsTrue();

        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(token.Split('.')[1]));
        using var scope = Factory.Services.CreateScope();
        await using var actor = scope.ServiceProvider.GetRequiredService<ActorRepositoryProvider>().Open(owner.Did);
        await actor.TransactDbAsync(async db =>
        {
            db.SpaceCredentialRevocations.Add(new SpaceCredentialRevocation
            {
                Space = space, CredentialId = payload.RootElement.GetProperty("jti").GetString()!,
                Expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
            });
            return await db.SaveChangesAsync();
        });

        using var revoked = await CredentialReadAsync(client, "listRecords", query, token, owner.Did, holder, null);
        await ErrorAsync(revoked, "InvalidCredential");
    }

    private static string Reference(AccountInfo owner) => $"at:space/{owner.Did}/{SpaceType}/self";

    private static string Query(string space, string repo) => "?space=" + Uri.EscapeDataString(space) + "&repo=" + Uri.EscapeDataString(repo);

    private static Dictionary<string, object> Value(string text) => new() { ["$type"] = Collection, ["text"] = text };

    private static Dictionary<string, object?> Operation(string action, string key, object? value) => new()
    {
        ["$type"] = "com.atproto.space.applyWrites#" + action,
        ["collection"] = Collection, ["rkey"] = key, ["value"] = value
    };

    private static async Task CreateSpaceAsync(HttpClient client, AccountInfo owner, object policy)
    {
        using var response = await PostAsync(client, owner, "createSpace", new { spaceType = SpaceType, skey = "self", policy });
        response.EnsureSuccessStatusCode();
    }

    private static async Task ErrorAsync(HttpResponseMessage response, string error)
    {
        await Assert.That(response.IsSuccessStatusCode).IsFalse();
        await Assert.That((await AuthTestHelper.ReadJsonAsync(response)).GetProperty("error").GetString()).IsEqualTo(error);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, AccountInfo? account, string method, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Prefix + method) { Content = JsonContent.Create(body) };
        SetAccountAuth(request, account);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> ReadAsync(HttpClient client, AccountInfo? account, string method, string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Prefix + method + query);
        SetAccountAuth(request, account);
        return await client.SendAsync(request);
    }

    private static void SetAccountAuth(HttpRequestMessage request, AccountInfo? account)
    {
        if (account is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
    }

    private static async Task<HttpResponseMessage> CredentialReadAsync(HttpClient client, string method, string query,
        string token, string audience, ECDsa holder, string? acceptSignature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Prefix + method + query);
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
}
