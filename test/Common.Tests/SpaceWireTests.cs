using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.CommonWeb.Generated;
using BlueNilePds.Core.CommonWeb.Spaces;
using CarpaNet;
using ComAtproto.Space;

namespace BlueNilePds.Core.Common.Tests;

public class SpaceWireTests
{
    [Test]
    public async Task ReferenceUrisRoundTripAsync()
    {
        var fixture = ReadFixture();
        var space = fixture.GetProperty("space").GetString()!;
        var record = fixture.GetProperty("uri").GetString()!;

        await Assert.That(SpaceReference.TryParse(space, out var reference)).IsTrue();
        await Assert.That(reference!.Authority).IsEqualTo(fixture.GetProperty("authority").GetString());
        await Assert.That(reference.ToString()).IsEqualTo(space);
        await Assert.That(SpaceRecordUri.TryParse(record, out var uri)).IsTrue();
        await Assert.That(uri!.Space).IsEqualTo(reference);
        await Assert.That(uri.Author).IsEqualTo(fixture.GetProperty("repo").GetString());
        await Assert.That(uri.ToString()).IsEqualTo(record);
    }

    [Test]
    [Arguments("at:space/did:example:space/com.example.forum/..")]
    [Arguments("at:space/did:example:space/com.example.forum/self\n")]
    [Arguments("at:space/did:example:space/com.example.forum/self/")]
    [Arguments("at:space/did:example:space/com.example.forum/self?secret=1")]
    [Arguments("at:space/writer.example/com.example.forum/self")]
    [Arguments("at:space/did:example:space/com.example.-forum/self")]
    [Arguments("at://did:example:space/com.example.forum/self")]
    public async Task RejectsInvalidSpaceReferencesAsync(string value)
    {
        await Assert.That(SpaceReference.TryParse(value, out _)).IsFalse();
    }

    [Test]
    public async Task EnforcesKeyLengthAndRecordShapeAsync()
    {
        const string prefix = "at:space/did:example:space/com.example.forum/";
        await Assert.That(SpaceReference.TryParse(prefix + new string('a', 512), out _)).IsTrue();
        await Assert.That(SpaceReference.TryParse(prefix + new string('a', 513), out _)).IsFalse();
        await Assert.That(SpaceRecordUri.TryParse(prefix + "self/did:example:author/com.example.post", out _)).IsFalse();
        await Assert.That(SpaceRecordUri.TryParse(prefix + "self/did:example:author/com.example.post/key#fragment", out _)).IsFalse();
        var publicUri = new ATUri("at://did:example:space/com.example.forum/self");
        await Assert.That(publicUri.Authority).IsEqualTo("did:example:space");
        await Assert.That(SpaceRecordUri.TryParse(publicUri.Value, out _)).IsFalse();
    }

    [Test]
    public async Task CommitMatchesReferenceJsonAndCborAsync()
    {
        var fixture = ReadFixture();
        var json = fixture.GetProperty("commit");
        var cbor = Convert.FromBase64String(fixture.GetProperty("commitCbor").GetString()!);
        var commit = json.Deserialize<DefsCommit>(SpaceWireJson.Options)!;

        await Assert.That(Convert.ToHexStringLower(commit.Data))
            .IsEqualTo(fixture.GetProperty("digestHex").GetString());
        var encoded = JsonSerializer.SerializeToElement(commit, SpaceWireJson.Options);
        await Assert.That(JsonElement.DeepEquals(encoded, json)).IsTrue();

        var serializer = CarpaNetGeneratedContexts.CborSerializer;
        var fromCbor = serializer.Deserialize<DefsCommit>(cbor)!;
        await Assert.That(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(fromCbor, SpaceWireJson.Options), json))
            .IsTrue();
        await Assert.That(CanonicalDagCbor.Encode(encoded).SequenceEqual(cbor)).IsTrue();
    }

    [Test]
    public async Task PreservesAnUnknownPolicyThroughJsonAsync()
    {
        const string json = """
            {"spaceType":"com.example.forum","policy":{"$type":"com.example.customPolicy","limit":5}}
            """;
        var input = JsonSerializer.Deserialize<SpaceWireJson.CreateSpace>(json, SpaceWireJson.Options)!;
        var output = JsonSerializer.SerializeToElement(input, SpaceWireJson.Options);
        await Assert.That(JsonElement.DeepEquals(output.GetProperty("policy"), input.Policy)).IsTrue();
        await Assert.That(input.Policy.GetProperty("$type").GetString()).IsEqualTo("com.example.customPolicy");
        var cbor = CanonicalDagCbor.Encode(input.Policy);
        var decoded = DagCborJson.ToJsonElement(PeterO.Cbor.CBORObject.DecodeFromBytes(cbor));
        await Assert.That(JsonElement.DeepEquals(decoded, input.Policy)).IsTrue();
    }

    [Test]
    public async Task ReadsSpaceDeclarationAndPermissionDocumentsAsync()
    {
        var declaration = ReadFixture("space-type.json");
        var parsed = SpaceTypeDeclaration.Read("com.example.forum", declaration);
        await Assert.That(parsed.Key).IsEqualTo("literal:self");
        await Assert.That(parsed.Collections.SequenceEqual(
            new[] { "com.example.forum.post", "org.example.reaction" })).IsTrue();
        await Assert.That(() => SpaceTypeDeclaration.Read("com.example.other", declaration))
            .Throws<JsonException>();

        var permissions = ReadFixture("permission-set.json");
        var permission = permissions.GetProperty("defs").GetProperty("main")
            .GetProperty("permissions")[0];
        await Assert.That(permission.GetProperty("resource").GetString()).IsEqualTo("space");
        await Assert.That(permission.GetProperty("spaceType").GetString()).IsEqualTo(parsed.Id);

        foreach (var document in new[] { declaration, permissions })
        {
            var bytes = CanonicalDagCbor.Encode(document);
            var roundTrip = DagCborJson.ToJsonElement(PeterO.Cbor.CBORObject.DecodeFromBytes(bytes));
            await Assert.That(JsonElement.DeepEquals(document, roundTrip)).IsTrue();
        }
    }

    private static JsonElement ReadFixture(string name = "reference.json") =>
        JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "Spaces", name)));
}
