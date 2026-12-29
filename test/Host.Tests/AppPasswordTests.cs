using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.AccountManager;
using Microsoft.Extensions.DependencyInjection;

namespace BlueNilePds.Host.Tests;

public class AppPasswordTests
{
    private static readonly TestWebAppFactory Factory = new();
    private HttpClient Client => Factory.CreateClient();

    private string UniqueHandle() => $"u{Guid.NewGuid():N}"[..10] + ".test";
    private string UniqueEmail() => $"e{Guid.NewGuid():N}"[..12] + "@test.test";

    private async Task<AccountInfo> CreateAccountAsync()
    {
        return await AccountHelper.CreateAccountAsync(Client, handle: UniqueHandle(), email: UniqueEmail());
    }

    [Test]
    public async Task CreateAppPassword_Succeeds()
    {
        var account = await CreateAccountAsync();

        var body = new Dictionary<string, object?> { ["name"] = "test-app" };
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.createAppPassword")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var response = await Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var json = await AuthTestHelper.ReadJsonAsync(response);
        await Assert.That(json.GetProperty("name").GetString()).IsEqualTo("test-app");
        await Assert.That(json.TryGetProperty("password", out _)).IsTrue();
    }

    [Test]
    public async Task ListAppPasswords_ReturnsCreated()
    {
        var account = await CreateAccountAsync();

        var createBody = new Dictionary<string, object?> { ["name"] = "my-app" };
        var createRequest = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.createAppPassword")
        {
            Content = new StringContent(JsonSerializer.Serialize(createBody), Encoding.UTF8, "application/json")
        };
        createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        await Client.SendAsync(createRequest);

        var listRequest = new HttpRequestMessage(HttpMethod.Get, "/xrpc/com.atproto.server.listAppPasswords");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var listResponse = await Client.SendAsync(listRequest);

        await Assert.That(listResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var json = await AuthTestHelper.ReadJsonAsync(listResponse);
        var passwords = json.GetProperty("passwords").EnumerateArray().ToList();
        await Assert.That(passwords.Count).IsGreaterThan(0);
        await Assert.That(passwords.Any(p => p.GetProperty("name").GetString() == "my-app")).IsTrue();
    }

    [Test]
    public async Task RevokeAppPassword_Succeeds()
    {
        var account = await CreateAccountAsync();

        var createBody = new Dictionary<string, object?> { ["name"] = "revoke-me" };
        var createRequest = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.createAppPassword")
        {
            Content = new StringContent(JsonSerializer.Serialize(createBody), Encoding.UTF8, "application/json")
        };
        createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        await Client.SendAsync(createRequest);

        var revokeBody = new Dictionary<string, object?> { ["name"] = "revoke-me" };
        var revokeRequest = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.revokeAppPassword")
        {
            Content = new StringContent(JsonSerializer.Serialize(revokeBody), Encoding.UTF8, "application/json")
        };
        revokeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var revokeResponse = await Client.SendAsync(revokeRequest);

        await Assert.That(revokeResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var listRequest = new HttpRequestMessage(HttpMethod.Get, "/xrpc/com.atproto.server.listAppPasswords");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var listResponse = await Client.SendAsync(listRequest);
        var json = await AuthTestHelper.ReadJsonAsync(listResponse);
        var passwords = json.GetProperty("passwords").EnumerateArray().ToList();
        await Assert.That(passwords.All(p => p.GetProperty("name").GetString() != "revoke-me")).IsTrue();
    }

    [Test]
    public async Task CreateAppPassword_DuplicateName_ReturnsError()
    {
        var account = await CreateAccountAsync();

        var body = new Dictionary<string, object?> { ["name"] = "dup-name" };
        for (int i = 0; i < 2; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.createAppPassword")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
            var response = await Client.SendAsync(request);

            if (i == 1)
            {
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            }
        }
    }

    private async Task<(int Status, JsonElement Body)> CallAsync(string method, string? jwt, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server." + method);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (jwt is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (text.Length == 0)
            text = "{}";
        return ((int)response.StatusCode, JsonDocument.Parse(text).RootElement);
    }

    private async Task<string> SignInAsync(AccountInfo account, string name, bool privileged = false)
    {
        var made = await CallAsync("createAppPassword", account.AccessJwt, new { name, privileged });
        var session = await CallAsync("createSession", null, new { identifier = account.Did, password = made.Body.GetProperty("password").GetString() });
        return session.Body.GetProperty("refreshJwt").GetString()!;
    }

    [Test]
    [Arguments(false, "com.atproto.appPass")]
    [Arguments(true, "com.atproto.appPassPrivileged")]
    public async Task RefreshingKeepsAnAppPasswordsLimits(bool privileged, string scope)
    {
        var account = await CreateAccountAsync();
        var refresh = await SignInAsync(account, "phone", privileged);
        for (var round = 0; round < 2; round++)
        {
            var (status, body) = await CallAsync("refreshSession", refresh);
            await Assert.That(status).IsEqualTo(200);
            var access = body.GetProperty("accessJwt").GetString()!;
            await Assert.That(new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(access).Claims.Single(claim => claim.Type == "scope").Value).IsEqualTo(scope);
            if (!privileged)
                await Assert.That((await CallAsync("createAppPassword", access, new { name = "more" })).Status).IsNotEqualTo(200);
            refresh = body.GetProperty("refreshJwt").GetString()!;
        }
    }

    [Test]
    public async Task RevokingAnAppPasswordEndsItsSessionsOnly()
    {
        var account = await CreateAccountAsync();
        var (phone, laptop) = (await SignInAsync(account, "phone"), await SignInAsync(account, "laptop"));
        await Assert.That((await CallAsync("revokeAppPassword", account.AccessJwt, new { name = "phone" })).Status).IsEqualTo(200);
        await Assert.That((await CallAsync("refreshSession", phone)).Status).IsEqualTo(401);
        await Assert.That((await CallAsync("refreshSession", laptop)).Status).IsEqualTo(200);
        await Assert.That((await CallAsync("refreshSession", account.RefreshJwt)).Status).IsEqualTo(200);
    }

    [Test]
    [Arguments("com.atproto.server.updateEmail")]
    [Arguments("com.atproto.server.requestEmailUpdate")]
    [Arguments("com.atproto.server.createAppPassword")]
    [Arguments("com.atproto.server.revokeAppPassword")]
    [Arguments("com.atproto.identity.requestPlcOperationSignature")]
    [Arguments("com.atproto.identity.signPlcOperation")]
    [Arguments("com.atproto.identity.submitPlcOperation")]
    [Arguments("com.atproto.identity.getRecommendedDidCredentials")]
    [Arguments("com.atproto.repo.importRepo")]
    public async Task AnAppPasswordDoesNotReachTheAccountItself(string method)
    {
        var account = await CreateAccountAsync();
        var session = await CallAsync("refreshSession", await SignInAsync(account, "phone", true));
        async Task<string> AskAsync(string jwt)
        {
            var verb = HttpMethod.Post;
            if (method.EndsWith("Credentials", StringComparison.Ordinal))
                verb = HttpMethod.Get;
            using var request = new HttpRequestMessage(verb, "/xrpc/" + method);
            if (verb == HttpMethod.Post)
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            using var response = await Client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }

        await Assert.That(await AskAsync(session.Body.GetProperty("accessJwt").GetString()!)).Contains("Bad token scope");
        await Assert.That(await AskAsync(account.AccessJwt)).DoesNotContain("Bad token scope");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ASignInStoresNoSessionOncePasswordsHaveChanged(bool withAppPassword)
    {
        var account = await CreateAccountAsync();
        var password = account.Password!;
        if (withAppPassword)
            password = (await CallAsync("createAppPassword", account.AccessJwt, new { name = "phone" })).Body.GetProperty("password").GetString()!;
        using var scope = Factory.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountRepository>();
        var login = await accounts.LoginAsync(account.Did, password);
        var session = await accounts.CreateSessionAsync(account.Did, login.AppPasswordName, login.AppPasswordScope, login.PasswordHash);
        await Assert.That((await CallAsync("refreshSession", session.RefreshJwt)).Status).IsEqualTo(200);

        using (var other = Factory.Services.CreateScope())
        {
            if (withAppPassword)
                await Assert.That((await CallAsync("revokeAppPassword", account.AccessJwt, new { name = "phone" })).Status).IsEqualTo(200);
            else
                await other.ServiceProvider.GetRequiredService<AccountRepository>().UpdatePasswordAsync(account.Did, "another-password-1");
        }
        await Assert.That(async () => await accounts.CreateSessionAsync(account.Did, login.AppPasswordName, login.AppPasswordScope, login.PasswordHash))
            .Throws<BlueNilePds.Pds.Xrpc.XRPCError>();
        await Assert.That((await CallAsync("refreshSession", session.RefreshJwt)).Status).IsEqualTo(401);
    }

    [Test]
    public async Task ASessionOfAnUnknownAppPasswordHasToSignInAgain()
    {
        // Earlier versions stored this name for every app password.
        var account = await CreateAccountAsync();
        using var scope = Factory.Services.CreateScope();
        var session = await scope.ServiceProvider.GetRequiredService<AccountRepository>().CreateSessionAsync(account.Did, "app-password", AuthScopes.AppPass);
        await Assert.That((await CallAsync("refreshSession", session.RefreshJwt)).Status).IsEqualTo(401);
    }

    [Test]
    public async Task AppPasswordToken_GrantsAccess()
    {
        var email = UniqueEmail();
        var handle = UniqueHandle();
        var account = await AccountHelper.CreateAccountAsync(Client, handle: handle, email: email);

        var createBody = new Dictionary<string, object?> { ["name"] = "login-app" };
        var createRequest = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.createAppPassword")
        {
            Content = new StringContent(JsonSerializer.Serialize(createBody), Encoding.UTF8, "application/json")
        };
        createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessJwt);
        var createResponse = await Client.SendAsync(createRequest);
        var createJson = await AuthTestHelper.ReadJsonAsync(createResponse);
        var appPassword = createJson.GetProperty("password").GetString();

        var loginBody = new Dictionary<string, object?>
        {
            ["identifier"] = email,
            ["password"] = appPassword
        };
        var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.createSession")
        {
            Content = new StringContent(JsonSerializer.Serialize(loginBody), Encoding.UTF8, "application/json")
        };
        var loginResponse = await Client.SendAsync(loginRequest);

        await Assert.That(loginResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }
}
