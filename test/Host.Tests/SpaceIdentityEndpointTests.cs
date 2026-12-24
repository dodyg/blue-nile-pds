using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Core.Identity;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.ActorStore.Spaces;
using Microsoft.Extensions.DependencyInjection;
using DidDoc = BlueNilePds.Core.CommonWeb.DidDoc;

namespace BlueNilePds.Host.Tests;

public class SpaceIdentityEndpointTests
{
    private static readonly TestWebAppFactory Factory = new();

    [Test]
    public async Task NewAccountPublishesItsStoredKemKeyAndProtectsItFromReplacement()
    {
        using var client = Factory.CreateClient();
        var account = await CreateAccountAsync(client);
        using var scope = Factory.Services.CreateScope();
        var keys = scope.ServiceProvider.GetRequiredService<ActorKemKeys>();
        var publicKey = keys.GetPublicKey(account.Did);
        await Assert.That(publicKey).IsNotNull();

        var resolver = scope.ServiceProvider.GetRequiredService<IdResolver>();
        var document = await resolver.DidResolver.EnsureResolveAsync(account.Did);
        var method = DidDoc.GetVerificationMaterial(document, SpaceKem.VerificationMethod);
        await Assert.That("did:key:" + method?.publicKeyMultibase).IsEqualTo(publicKey);
        using var published = keys.OpenPublished(account.Did, publicKey);
        await Assert.That(published).IsNotNull();
        await Assert.That(keys.OpenPublished(account.Did, "wrong")).IsNull();

        using var recommendation = new HttpRequestMessage(HttpMethod.Get, "/xrpc/com.atproto.identity.getRecommendedDidCredentials");
        recommendation.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        using var response = await client.SendAsync(recommendation);
        response.EnsureSuccessStatusCode();
        var body = await AuthTestHelper.ReadJsonAsync(response);
        await Assert.That(body.GetProperty("verificationMethods").GetProperty(SpaceKem.VerificationMethod).GetString())
            .IsEqualTo(publicKey);

        using var sign = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.identity.signPlcOperation");
        sign.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        sign.Content = JsonContent.Create(new
        {
            operation = new
            {
                type = "plc_operation",
                prev = "example",
                rotationKeys = Array.Empty<string>(),
                verificationMethods = new Dictionary<string, string>(),
                alsoKnownAs = Array.Empty<string>(),
                services = new Dictionary<string, object>()
            }
        });
        using var refused = await client.SendAsync(sign);
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = await AuthTestHelper.ReadJsonAsync(refused);
        await Assert.That(error.GetProperty("message").GetString()).Contains("preserve");
    }

    [Test]
    public async Task KemReservationReturnsAUsableP256DidKey()
    {
        using var client = Factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/xrpc/com.atproto.server.reserveKemKey", new { did = "did:web:example.com" });
        response.EnsureSuccessStatusCode();
        var result = await AuthTestHelper.ReadJsonAsync(response);
        var key = P256Keys.ReadPublicKey(result.GetProperty("kemKey").GetString()!);
        await Assert.That(key.Q.X!.Length).IsEqualTo(32);
    }

    [Test]
    public async Task SpacesScopeRequiresExplicitInteractiveApproval()
    {
        using var client = Factory.CreateClient();
        var account = await CreateAccountAsync(client);
        const string route = "/oauth/authorize?client_id=spaces-test&redirect_uri=http%3A%2F%2Flocalhost%2Fcb&code_challenge=test&response_type=code&scope=";
        using var invalid = await client.GetAsync(route + Uri.EscapeDataString("atproto space:*?action=any"));
        await Assert.That((await AuthTestHelper.ReadJsonAsync(invalid)).GetProperty("error").GetString()).IsEqualTo("invalid_scope");

        const string scope = "atproto space:com.example.forum?action=read_self";
        using var silent = await client.GetAsync(route + Uri.EscapeDataString(scope) + "&prompt=none");
        await Assert.That((await AuthTestHelper.ReadJsonAsync(silent)).GetProperty("error").GetString()).IsEqualTo("consent_required");

        using var authorize = await client.GetAsync(route + Uri.EscapeDataString(scope));
        authorize.EnsureSuccessStatusCode();
        var session = await AuthTestHelper.ReadJsonAsync(authorize);
        var id = session.GetProperty("authorization_id").GetString()!;
        await Assert.That(session.GetProperty("scope").GetString()).IsEqualTo(scope);

        using var denied = await ConsentAsync(false);
        await Assert.That((await AuthTestHelper.ReadJsonAsync(denied)).GetProperty("error").GetString()).IsEqualTo("consent_required");
        using var approved = await ConsentAsync(true);
        approved.EnsureSuccessStatusCode();
        var redirect = await AuthTestHelper.ReadJsonAsync(approved);
        await Assert.That(redirect.GetProperty("redirect").GetString()).Contains("code=");

        async Task<HttpResponseMessage> ConsentAsync(bool approve)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/authorize/consent");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
            request.Content = JsonContent.Create(new { authorizationId = id, approveSpacePermissions = approve });
            return await client.SendAsync(request);
        }
    }

    private static Task<AccountInfo> CreateAccountAsync(HttpClient client)
    {
        var name = Guid.NewGuid().ToString("N")[..10];
        return AccountHelper.CreateAccountAsync(client, handle: $"space{name}.test", email: $"space{name}@test.test");
    }
}
