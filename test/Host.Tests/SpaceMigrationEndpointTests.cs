using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Core.Did;
using BlueNilePds.Core.Identity;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Config;
using Microsoft.Extensions.DependencyInjection;
using Operations = BlueNilePds.Core.Did.Operations;

namespace BlueNilePds.Host.Tests;

public class SpaceMigrationEndpointTests
{
    private const string SpaceType = "com.example.forum";
    private const string Collection = "com.example.forum.post";
    private const string DestinationDid = "did:web:space-target.example.test";
    private const string DestinationUrl = "https://space-target.example.test";
    private static readonly TestWebAppFactory Source = new();
    private static readonly TestWebAppFactory Destination = new(new Dictionary<string, string?>
    {
        ["Config:PDS_HOSTNAME"] = "space-target.example.test",
        ["Config:PDS_JWT_SECRET"] = "abcdef0123456789abcdef0123456789",
        ["Config:PDS_ACCEPTING_SPACE_IMPORTS"] = "true"
    });

    [Test]
    public async Task MovesAnAuthorityAndItsPrivateDataBetweenIndependentPdsHosts()
    {
        using var source = Source.CreateClient();
        using var destination = Destination.CreateClient();
        var account = await AccountHelper.CreateAccountAsync(source);
        var member = await AccountHelper.CreateAccountAsync(source);
        var did = account.Did;
        var space = $"at:space/{did}/{SpaceType}/self";
        var query = "?space=" + Uri.EscapeDataString(space);
        var repoQuery = query + "&repo=" + Uri.EscapeDataString(did);
        await OkAsync(source, "com.atproto.space.createSpace", account.AccessJwt, JsonContent.Create(new
        {
            spaceType = SpaceType, skey = "self", policy = new Dictionary<string, object>
            {
                ["$type"] = AuthorityPolicy.Member, ["publishPolicy"] = true, ["publishMembers"] = true
            }
        }));
        await OkAsync(source, "com.atproto.memberspace.putMembers", account.AccessJwt,
            JsonContent.Create(new { space, members = new[] { new { did = member.Did, read = true, write = false } } }));

        var attachment = Encoding.UTF8.GetBytes("private attachment");
        using var uploaded = await SendAsync(source, "com.atproto.repo.uploadBlob", account.AccessJwt, Blob(attachment));
        uploaded.EnsureSuccessStatusCode();
        var blob = (await AuthTestHelper.ReadJsonAsync(uploaded)).GetProperty("blob");
        var cid = blob.GetProperty("ref").GetProperty("$link").GetString()!;
        await OkAsync(source, "com.atproto.space.createRecord", account.AccessJwt,
            JsonContent.Create(new
            {
                space, repo = did, collection = Collection, rkey = "note",
                record = new Dictionary<string, object> { ["$type"] = Collection, ["text"] = "private data", ["attachment"] = blob }
            }));

        var method = Uri.EscapeDataString("com.atproto.server.createAccount");
        using var serviceToken = await SendAsync(source,
            "com.atproto.server.getServiceAuth?aud=" + Uri.EscapeDataString(DestinationDid) + "&lxm=" + method, account.AccessJwt);
        serviceToken.EnsureSuccessStatusCode();
        var serviceJwt = (await AuthTestHelper.ReadJsonAsync(serviceToken)).GetProperty("token").GetString()!;
        using var created = await SendAsync(destination, "com.atproto.server.createAccount", serviceJwt,
            JsonContent.Create(new { did, handle = account.Handle, email = account.Email, password = account.Password }));
        created.EnsureSuccessStatusCode();
        var destAuth = (await AuthTestHelper.ReadJsonAsync(created)).GetProperty("accessJwt").GetString()!;

        await OkAsync(source, "com.atproto.server.deactivateAccount", account.AccessJwt, JsonContent.Create(new { }));
        using var listed = await SendAsync(source, "com.atproto.space.listSpaces", account.AccessJwt);
        listed.EnsureSuccessStatusCode();
        await Assert.That((await AuthTestHelper.ReadJsonAsync(listed)).GetProperty("spaces")[0].GetProperty("space").GetString())
            .IsEqualTo(space);

        var metadata = await DownloadAsync(source, "com.atproto.space.exportSpaceMeta" + query, account.AccessJwt);
        var repo = await DownloadAsync(source, "com.atproto.space.getRepo" + repoQuery, account.AccessJwt);
        var sourceCommit = await ReadCommitAsync(repo);
        await OkAsync(destination, "com.atproto.space.importSpaceMeta", destAuth, Archive(metadata));
        await OkAsync(destination, "com.atproto.space.importRepo", destAuth, Archive(repo));
        await OkAsync(destination, "com.atproto.repo.uploadBlob", destAuth, Blob(attachment));

        using var truncated = await SendAsync(destination, "com.atproto.space.importRepo", destAuth, Archive(repo[..^1]));
        await Assert.That(truncated.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await AuthTestHelper.ReadJsonAsync(truncated)).GetProperty("error").GetString())
            .IsEqualTo("InvalidRepoFile");
        var damaged = repo.ToArray();
        var marker = damaged.AsSpan().IndexOf("private data"u8);
        await Assert.That(marker > 0).IsTrue();
        damaged[marker] = (byte)'P';
        using var mismatch = await SendAsync(destination, "com.atproto.space.importRepo", destAuth, Archive(damaged));
        await Assert.That((await AuthTestHelper.ReadJsonAsync(mismatch)).GetProperty("error").GetString())
            .IsEqualTo("InvalidRepoFile");

        var restoredArchive = await DownloadAsync(destination, "com.atproto.space.getRepo" + repoQuery, destAuth);
        var restored = await ReadCommitAsync(restoredArchive);
        if (Environment.GetEnvironmentVariable("BLUENILE_TEST_STAR_CAPTURE_DIR") is { Length: > 0 } capture)
        {
            Directory.CreateDirectory(capture);
            await File.WriteAllBytesAsync(Path.Combine(capture, "source.star"), repo);
            await File.WriteAllBytesAsync(Path.Combine(capture, "destination.star"), restoredArchive);
            await File.WriteAllBytesAsync(Path.Combine(capture, "source-meta.star"), metadata);
        }
        await Assert.That(Convert.ToHexString(restored.Data)).IsEqualTo(Convert.ToHexString(sourceCommit.Data));
        await OkAsync(destination, "com.atproto.space.importSpaceMeta", destAuth, Archive(metadata));
        await OkAsync(destination, "com.atproto.space.importRepo", destAuth, Archive(repo));
        var repeated = await ReadCommitAsync(await DownloadAsync(destination, "com.atproto.space.getRepo" + repoQuery, destAuth));
        await Assert.That(repeated.Rev).IsEqualTo(restored.Rev);

        await PublishDestinationAsync(did, destination, destAuth);
        await OkAsync(destination, "com.atproto.server.activateAccount", destAuth, JsonContent.Create(new { }));
        using var members = await SendAsync(destination, "com.atproto.memberspace.listMembers" + query, destAuth);
        members.EnsureSuccessStatusCode();
        await Assert.That((await AuthTestHelper.ReadJsonAsync(members)).GetProperty("members")[0].GetProperty("did").GetString())
            .IsEqualTo(member.Did);

        using var privateBlob = await SendAsync(destination, "com.atproto.space.getBlob" + repoQuery + "&cid=" + cid, destAuth);
        privateBlob.EnsureSuccessStatusCode();
        await Assert.That(Convert.ToHexString(await privateBlob.Content.ReadAsByteArrayAsync())).IsEqualTo(Convert.ToHexString(attachment));
        using var publicBlob = await destination.GetAsync("/xrpc/com.atproto.sync.getBlob?did=" + did + "&cid=" + cid);
        await Assert.That(publicBlob.IsSuccessStatusCode).IsFalse();

        using var share = SpaceKem.CreateKey();
        var key = SpaceKem.GetPublicKey(share);
        using var signedSnapshot = new HttpRequestMessage(HttpMethod.Get, "/xrpc/com.atproto.space.getRepo" + repoQuery);
        signedSnapshot.Headers.Authorization = new AuthenticationHeaderValue("Bearer", destAuth);
        signedSnapshot.Headers.TryAddWithoutValidation("Accept-Signature",
            $"sig=(\"atproto-space-commit\";sf);keyid=\"{key}\";tag=\"atproto-space-commit\"");
        using var signed = await destination.SendAsync(signedSnapshot);
        signed.EnsureSuccessStatusCode();
        await Assert.That(signed.Headers.Contains("signature")).IsTrue();
    }

    private static async Task PublishDestinationAsync(string did, HttpClient destination, string token)
    {
        using var response = await SendAsync(destination, "com.atproto.identity.getRecommendedDidCredentials", token);
        response.EnsureSuccessStatusCode();
        var methods = (await AuthTestHelper.ReadJsonAsync(response)).GetProperty("verificationMethods").Deserialize<Dictionary<string, string>>()!;
        using var scope = Source.Services.CreateScope();
        var plc = scope.ServiceProvider.GetRequiredService<PlcClient>();
        var head = (await plc.GetCurrentOperationAsync(did))!.Value;
        var services = head.Operation.Services;
        services["atproto_pds"] = head.Operation.Services["atproto_pds"] with { Endpoint = DestinationUrl };
        var operation = new AtProtoOp
        {
            Type = head.Operation.Type, AlsoKnownAs = head.Operation.AlsoKnownAs, Prev = head.Cid,
            RotationKeys = head.Operation.RotationKeys, Services = services, VerificationMethods = methods
        };
        var signer = scope.ServiceProvider.GetRequiredService<SecretsConfig>().PlcRotationKey;
        await plc.SendOperationAsync(did, new SignedOp<AtProtoOp>
        {
            Op = operation, Sig = await Operations.GetSignatureAsync(operation.ToCborObject(), signer)
        });
    }

    private static async Task<ComAtproto.Space.DefsCommit> ReadCommitAsync(byte[] bytes)
    {
        using var input = new MemoryStream(bytes);
        var reader = await SpaceStar.OpenAsync(input, bytes.Length, CancellationToken.None);
        return SpaceRepoStar.ReadCommit(reader.Metadata);
    }

    private static async Task<byte[]> DownloadAsync(HttpClient client, string method, string bearer)
    {
        using var response = await SendAsync(client, method, bearer);
        response.EnsureSuccessStatusCode();
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo(SpaceStar.MediaType);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static ByteArrayContent Archive(byte[] bytes) => new(bytes) { Headers = { ContentType = new(SpaceStar.MediaType) } };
    private static ByteArrayContent Blob(byte[] bytes) => new(bytes) { Headers = { ContentType = new("text/plain") } };

    private static async Task OkAsync(HttpClient client, string method, string bearer, HttpContent content)
    {
        using var response = await SendAsync(client, method, bearer, content);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(method + " returned " + response.StatusCode + " " + await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string bearer, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, "/xrpc/" + method) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await client.SendAsync(request);
    }
}
