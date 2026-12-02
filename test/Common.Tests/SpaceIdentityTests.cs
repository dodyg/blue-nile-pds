using BlueNilePds.Core.CID;
using ComAtproto.Space;
using System.Security.Cryptography;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;

namespace BlueNilePds.Core.Common.Tests;

public class SpaceIdentityTests
{
    [Test]
    public async Task DecapsulationMatchesReferenceExportAsync()
    {
        var vector = await ReadVectorAsync();
        var parameters = P256Keys.ReadPublicKey(vector.GetProperty("kemKey").GetString()!);
        parameters.D = new byte[32];
        parameters.D[^1] = 3; // Public test scalar from generate.mjs.
        using var key = ECDiffieHellman.Create(parameters);
        using var reopened = SpaceKem.ImportKey(key.ExportPkcs8PrivateKey());
        var input = vector.GetProperty("commitMac").GetProperty("acceptSignature").GetString()!;
        var share = input.Split('"')[3];

        await Assert.That(SpaceKem.GetPublicKey(reopened)).IsEqualTo(vector.GetProperty("kemKey").GetString());
        await Assert.That(Convert.ToBase64String(SpaceKem.Decapsulate(reopened, share)))
            .IsEqualTo(vector.GetProperty("sharedSecret").GetString());
    }

    [Test]
    public async Task CredentialChecksHolderAudienceTimeAndRevocationAsync()
    {
        var vector = await ReadVectorAsync();
        var issued = vector.GetProperty("iat").GetInt64();
        var clock = new TestClock(DateTimeOffset.FromUnixTimeSeconds(issued));
        var verifier = new SpaceCredentialVerifier(clock);
        var headers = vector.GetProperty("requestHeaders");
        var authorization = headers.GetProperty("authorization").GetString()!;
        var audience = headers.GetProperty("atproto-space-audience").GetString()!;
        var input = headers.GetProperty("signature-input").GetString()!;
        var signature = headers.GetProperty("signature").GetString()!;
        var issuerKey = vector.GetProperty("issuerKey").GetString()!;
        await Assert.That(SpaceReference.TryParse(vector.GetProperty("space").GetString(), out var space)).IsTrue();

        async Task<SpaceCredential?> VerifyAsync(string target, string header, bool revoked = false) =>
            await verifier.VerifyRequestAsync(authorization, target, input, header, space!, audience,
                (_, fresh, _) => Task.FromResult(fresh ? issuerKey : null),
                (_, _, _) => Task.FromResult(revoked));

        var valid = await VerifyAsync(audience, signature);
        await Assert.That(valid?.HolderKey).IsEqualTo(vector.GetProperty("holderKey").GetString());
        await Assert.That(await VerifyAsync("did:example:wrong", signature)).IsNull();
        await Assert.That(await VerifyAsync(audience, "sig=:")).IsNull();
        await Assert.That(await VerifyAsync(audience, signature, revoked: true)).IsNull();

        clock.Now = clock.Now.AddHours(1);
        await Assert.That(await VerifyAsync(audience, signature)).IsNull();
    }

    [Test]
    public async Task DelegationChecksSpaceAndConsumesOnceAsync()
    {
        var vector = await ReadVectorAsync();
        var verifier = new SpaceCredentialVerifier(new TestClock(
            DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("iat").GetInt64())));
        var token = vector.GetProperty("delegationToken").GetString()!;
        var issuerKey = vector.GetProperty("issuerKey").GetString()!;
        await Assert.That(SpaceReference.TryParse(vector.GetProperty("space").GetString(), out var space)).IsTrue();
        await Assert.That(SpaceReference.TryParse(space!.ToString().Replace("/general", "/other"), out var wrong)).IsTrue();
        var consumed = new HashSet<string>(StringComparer.Ordinal);

        Task<string?> VerifyAsync(SpaceReference reference) => verifier.VerifyDelegationAsync(token, reference,
            (_, _, _) => Task.FromResult<string?>(issuerKey),
            (issuer, id, _, _) => Task.FromResult(consumed.Add(issuer + ":" + id)));

        await Assert.That(await VerifyAsync(wrong!)).IsNull();
        await Assert.That(await VerifyAsync(space)).IsEqualTo(vector.GetProperty("repo").GetString());
        await Assert.That(await VerifyAsync(space)).IsNull();
    }

    [Test]
    public async Task MatchesSpecificAuthorityAndCollectionWithoutExpandingReadSelfAsync()
    {
        const string account = "did:example:space";
        await Assert.That(SpaceReference.TryParse("at:space/did:example:space/com.example.forum/general", out var space)).IsTrue();
        var permission = SpacePermission.Parse("space:com.example.forum?authority=did%3Aexample%3Aspace&skey=general&collection=com.example.post&action=read_self&action=create&manage=update")!;
        await Assert.That(permission.AllowsAction(account, space!, SpaceAction.ReadSelf)).IsTrue();
        await Assert.That(permission.AllowsAction(account, space!, SpaceAction.Read)).IsFalse();
        await Assert.That(permission.AllowsAction(account, space!, SpaceAction.Create, "com.example.post")).IsTrue();
        await Assert.That(permission.AllowsAction(account, space!, SpaceAction.Create, "com.example.other")).IsFalse();
        await Assert.That(permission.AllowsManagement(account, space!, SpaceManagement.Update)).IsTrue();
        await Assert.That(permission.AllowsManagement("did:example:other", space!, SpaceManagement.Update)).IsFalse();
        await Assert.That(SpacePermission.Parse("space:com.example.forum?spaceType=*")).IsNull();
        await Assert.That(SpacePermission.Parse("space:*?authority=*&authority=self")).IsNull();
        await Assert.That(SpacePermission.Parse("space:*?action=read&action=read")).IsNull();
    }

    [Test]
    public async Task ListingRequiresAGrantCoveringAllRequestedFiltersAsync()
    {
        const string account = "did:example:space";
        const string spaceType = "com.example.forum";
        var ownSpaces = SpacePermission.Parse("space:com.example.forum?action=read_self")!;
        var specificSpace = SpacePermission.Parse("space:com.example.forum?skey=general&action=read")!;
        var allSpaces = SpacePermission.Parse("space:*?authority=*&action=read")!;
        await Assert.That(ownSpaces.AllowsListing(account, account, spaceType)).IsTrue();
        await Assert.That(ownSpaces.AllowsListing(account, null, spaceType)).IsFalse();
        await Assert.That(ownSpaces.AllowsListing(account, account, null)).IsFalse();
        await Assert.That(specificSpace.AllowsListing(account, account, spaceType)).IsFalse();
        await Assert.That(allSpaces.AllowsListing(account, null, null)).IsTrue();
    }

    [Test]
    public async Task ResponseMacsMatchReferenceHeadersAsync()
    {
        var vector = await ReadVectorAsync();
        var parameters = P256Keys.ReadPublicKey(vector.GetProperty("kemKey").GetString()!);
        parameters.D = new byte[32];
        parameters.D[^1] = 3;
        using var key = ECDiffieHellman.Create(parameters);

        var commit = vector.GetProperty("commit").Deserialize<DefsCommit>(SpaceWireJson.Options)!;
        await Assert.That(SpaceRecordUri.TryParse(vector.GetProperty("uri").GetString(), out var uri)).IsTrue();

        var commitVector = vector.GetProperty("commitMac");
        var recordVector = vector.GetProperty("recordMac");
        var commitMac = SpaceResponseMacFactory.CreateCommit(commitVector.GetProperty("acceptSignature").GetString()!, key, commit);
        var recordMac = SpaceResponseMacFactory.CreateRecord(recordVector.GetProperty("acceptSignature").GetString()!,
            key, uri!, Cid.FromString(vector.GetProperty("cid").GetString()!));

        await AssertMacAsync(commitVector, commitMac);
        await AssertMacAsync(recordVector, recordMac);
        await Assert.That(() => SpaceResponseMacFactory.CreateCommit(recordVector.GetProperty("acceptSignature").GetString()!, key, commit))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task StarWriterMatchesReferenceArchiveAsync()
    {
        var vector = await ReadVectorAsync();
        var commit = vector.GetProperty("commit").Deserialize<DefsCommit>(SpaceWireJson.Options)!;
        using var output = new MemoryStream();
        await SpaceRepoStar.WriteAsync(output, commit, RecordsAsync(vector), CancellationToken.None);
        await Assert.That(Convert.ToBase64String(output.ToArray())).IsEqualTo(vector.GetProperty("repoStar").GetString());
    }

    private static async IAsyncEnumerable<(string Collection, string Key, byte[] Content)> RecordsAsync(JsonElement vector)
    {
        await Task.CompletedTask;
        yield return (vector.GetProperty("collection").GetString()!, vector.GetProperty("rkey").GetString()!,
            Convert.FromBase64String(vector.GetProperty("recordCbor").GetString()!));
    }

    private static async Task AssertMacAsync(JsonElement vector, SpaceResponseMac mac)
    {
        var expected = vector.GetProperty("responseHeaders");
        await Assert.That(mac.CoveredValue).IsEqualTo(expected.GetProperty(mac.CoveredHeader).GetString());
        await Assert.That(mac.SignatureInput).IsEqualTo(expected.GetProperty("signature-input").GetString());
        await Assert.That(mac.Signature).IsEqualTo(expected.GetProperty("signature").GetString());
    }

    private static async Task<JsonElement> ReadVectorAsync() => JsonSerializer.Deserialize<JsonElement>(
        await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Spaces", "reference.json")));

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
