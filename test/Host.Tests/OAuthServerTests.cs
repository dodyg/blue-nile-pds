using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Host.Tests.Infrastructure;
using BlueNilePds.Pds.AccountManager;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueNilePds.Host.Tests;

public class OAuthServerTests
{
    private const string App = "https://app.example/client.json";
    private const string Callback = "https://app.example/callback";
    private const string Everything = "atproto transition:generic transition:email transition:chat.bsky repo:com.example.post repo:com.example.note?action=create " +
        "blob:image/* rpc:com.example.read?aud=* account:email account:email?action=manage identity:handle identity:*";
    private const string Appview = "did:web:appview.bsky.social#bsky_appview";

    private static readonly AppDirectory Apps = new();
    private static readonly Lazy<WebApplicationFactory<Program>> Factory = new(() =>
    {
        Apps.Documents[App] = AppDirectory.Metadata(App, Callback, Everything);
        Apps.Documents["https://other.example/client.json"] = AppDirectory.Metadata("https://other.example/client.json", Callback, Everything);
        return Apps.Attach(new TestWebAppFactory(new Dictionary<string, string?> { ["Config:PDS_GROUPS_ENABLED"] = "true" }));
    });

    [Test]
    public async Task AnApprovalDoesNotOutliveThePasswordItWasGivenWith()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http, handle: $"p{Guid.NewGuid().ToString("N")[..12]}.test");
        using var scope = Factory.Value.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountRepository>();
        var store = scope.ServiceProvider.GetRequiredService<OAuthStore>();
        var client = new OAuthClient("https://late.example/client.json", null, false, false, false, true, [], []);
        var request = new OAuthRequest("https://late.example/", "atproto", "", "", "query", null, null, [], [], []);
        async Task<string> PushAsync() => (await store.FindAsync(await store.PushAsync(client, null, "key", request, default), client.Id, default))!.Value.Id;

        var old = (await accounts.LoginAsync(account.Did, account.Password!)).PasswordHash;
        await Assert.That(await store.ApproveAsync(await PushAsync(), account.Did, null, request, old, default)).IsNotNull();
        await Assert.That(await store.SetMemberAsync(await PushAsync(), account.Did, old, default)).IsNotNull();
        await accounts.UpdatePasswordAsync(account.Did, "another-password-1");
        await Assert.That(await store.ApproveAsync(await PushAsync(), account.Did, null, request, old, default)).IsNull();
        await Assert.That(await store.SetMemberAsync(await PushAsync(), account.Did, old, default)).IsNull();
    }

    private static HttpClient Http() => Factory.Value.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Test]
    public async Task AnEmailAddressDoesNotRevealItsHandle()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        foreach (var hint in new[] { account.Email, "nobody-here@example.com" })
        {
            app.Verifier = OAuthTestClient.NewId();
            var (status, body) = await app.PushAsync("atproto", hint: hint);
            await Assert.That(status).IsEqualTo(HttpStatusCode.Created).Because(body.GetRawText());
            var uri = body.GetProperty("request_uri").GetString()!;
            using var page = await http.GetAsync($"/oauth/authorize?client_id={Uri.EscapeDataString(App)}&request_uri={Uri.EscapeDataString(uri)}");
            var html = await page.Content.ReadAsStringAsync();
            await Assert.That(html).Contains(hint).And.DoesNotContain("Signing in as").And.DoesNotContain("@" + account.Handle);
        }
    }

    [Test]
    public async Task AnotherAccountsEmailAddressGetsTheSameAnswerAsAnUnknownOne()
    {
        using var http = Http();
        var (account, other) = (await AccountHelper.CreateAccountAsync(http), await AccountHelper.CreateAccountAsync(http));
        using var app = new OAuthTestClient(http, App, Callback);
        async Task<HttpResponseMessage> DecideAsync(string hint)
        {
            app.Verifier = OAuthTestClient.NewId();
            var (_, body) = await app.PushAsync("atproto", hint: hint);
            return await app.DecideAsync(body.GetProperty("request_uri").GetString()!, account.Handle, account.Password!);
        }

        foreach (var hint in new[] { other.Email!, "nobody-here@example.com" })
        {
            using var refused = await DecideAsync(hint);
            await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("The app asked for another account.");
        }
        using var accepted = await DecideAsync(account.Email!.ToUpperInvariant());
        await Assert.That(accepted.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
    }

    [Test]
    public async Task ACodeWhoseSessionCannotBeStoredStaysUsable()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        var code = await app.CodeAsync(account, "atproto");
        var trigger = "refuse_" + Guid.NewGuid().ToString("N");
        using var scope = Factory.Value.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueNilePds.Pds.AccountManager.Db.AccountManagerDb>().Database;
        await db.ExecuteSqlRawAsync($"CREATE TRIGGER {trigger} BEFORE INSERT ON token WHEN NEW.Did = '{account.Did}' BEGIN SELECT RAISE(ABORT, 'refused'); END");
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = app.Verifier, ["redirect_uri"] = Callback, ["client_id"] = App };
        await app.RenewAsync("ref-unknown"); // for the nonce
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token") { Content = new FormUrlEncodedContent(form) })
        {
            request.Headers.Add("DPoP", app.Proof("POST", "/oauth/token"));
            using var failed = await http.SendAsync(request);
            await Assert.That(failed.StatusCode).IsEqualTo(HttpStatusCode.InternalServerError);
        }
        await db.ExecuteSqlRawAsync($"DROP TRIGGER {trigger}");
        await Assert.That((await app.RedeemAsync(code)).Status).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task TheConsentPageNamesManagementHoweverItIsWritten()
    {
        using var http = Http();
        var (id, scope) = ("https://sly.example/client.json", "atproto space:com.example.forum?%6Danage=update");
        Apps.Documents[id] = AppDirectory.Metadata(id, Callback, scope);
        using var app = new OAuthTestClient(http, id, Callback);
        var (status, body) = await app.PushAsync(scope);
        await Assert.That(status).IsEqualTo(HttpStatusCode.Created).Because(body.GetRawText());
        using var page = await http.GetAsync($"/oauth/authorize?client_id={Uri.EscapeDataString(id)}&request_uri={Uri.EscapeDataString(body.GetProperty("request_uri").GetString()!)}");
        await Assert.That(await page.Content.ReadAsStringAsync()).Contains("manage those spaces");
    }

    [Test]
    public async Task AnAppSignsInWritesRenewsAndSignsOut()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        var answer = await app.SignInAsync(account, "atproto repo:com.example.post");
        await Assert.That(answer.GetProperty("token_type").GetString()).IsEqualTo("DPoP");
        await Assert.That(answer.GetProperty("sub").GetString()).IsEqualTo(account.Did);
        await Assert.That(answer.GetProperty("scope").GetString()).IsEqualTo("atproto repo:com.example.post");
        await Assert.That(answer.GetProperty("expires_in").GetInt64()).IsEqualTo(900);

        await OkAsync(await WriteAsync(app, account, "com.example.post"));
        var first = app.Access!;
        await Assert.That((await app.RenewAsync()).Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(app.Access).IsNotEqualTo(first);
        await OkAsync(await WriteAsync(app, account, "com.example.post"));

        // A query is not part of the proof, and this one is refused without it being checked that way.
        await OkAsync(await app.CallAsync("com.atproto.server.getSession", query: "?a=1"));

        await Assert.That((await app.PostAsync("/oauth/revoke", new() { ["token"] = app.Refresh! })).Status).IsEqualTo(HttpStatusCode.OK);
        await RefusedAsync(await app.CallAsync("com.atproto.server.getSession"), HttpStatusCode.Unauthorized, "InvalidToken");
        await Assert.That(await ErrorAsync(app.RenewAsync())).IsEqualTo("invalid_grant");
    }

    [Test]
    public async Task AnAccessTokenCanBeRevokedToo()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        await app.SignInAsync(account, "atproto");

        using var other = new OAuthTestClient(http, "https://other.example/client.json", Callback);
        await other.PostAsync("/oauth/revoke", new() { ["token"] = app.Access! });
        await OkAsync(await app.CallAsync("com.atproto.server.getSession"));

        await app.PostAsync("/oauth/revoke", new() { ["token"] = app.Access! });
        await RefusedAsync(await app.CallAsync("com.atproto.server.getSession"), HttpStatusCode.Unauthorized, "InvalidToken");
    }

    [Test]
    public async Task ThePageNamesTheAppAndChecksThePassword()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        var stranger = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        var uri = (await app.PushAsync("atproto repo:com.example.post blob:image/* identity:*", hint: account.Handle)).Body.GetProperty("request_uri").GetString()!;

        using var page = await app.OpenAsync(uri);
        var html = await page.Content.ReadAsStringAsync();
        await Assert.That(page.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(html).Contains("app.example wants to use your account").And.Contains(App).And.Contains("@" + account.Handle)
            .And.Contains("com.example.post").And.Contains("image/*").And.Contains("the keys that control your account");
        // Its name is only what it says about itself.
        await Assert.That(html).DoesNotContain("A Famous App");
        var policy = page.Headers.GetValues("Content-Security-Policy").Single();
        await Assert.That(policy).Contains("frame-ancestors 'none'").And.Contains("form-action 'self' https://app.example").And.DoesNotContain("script");

        foreach (var (who, password) in new[] { (account.Handle, "wrong"), (stranger.Handle, stranger.Password!), ("nobody.test", "x") })
        {
            using var refused = await app.DecideAsync(uri, who, password);
            await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(refused.Headers.Location).IsNull();
            await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("role=\"alert\"");
        }

        using var allowed = await app.DecideAsync(uri, account.Handle, account.Password!);
        await Assert.That(allowed.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        using var again = await app.DecideAsync(uri, account.Handle, account.Password!);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task AnAppPasswordCannotApprove()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var create = AuthTestHelper.CreateJsonRequest(HttpMethod.Post, "/xrpc/com.atproto.server.createAppPassword", new { name = "app" }).WithAuth("Bearer " + account.AccessJwt);
        using var created = await http.SendAsync(create);
        var password = (await AuthTestHelper.ReadJsonAsync(created)).GetProperty("password").GetString()!;

        using var app = new OAuthTestClient(http, App, Callback);
        var uri = (await app.PushAsync("atproto")).Body.GetProperty("request_uri").GetString()!;
        using var refused = await app.DecideAsync(uri, account.Handle, password);
        await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("not an app password");
    }

    [Test]
    public async Task CancellingTellsTheApp()
    {
        using var http = Http();
        using var app = new OAuthTestClient(http, App, Callback);
        var uri = (await app.PushAsync("atproto", form => form["response_mode"] = "fragment")).Body.GetProperty("request_uri").GetString()!;
        using var cancelled = await app.DecideAsync(uri, "", "", "deny");
        await Assert.That(cancelled.Headers.Location!.Fragment).Contains("error=access_denied").And.Contains("state=" + app.State);
        using var reopened = await app.OpenAsync(uri);
        await Assert.That(reopened.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        using var silent = new OAuthTestClient(http, App, Callback);
        uri = (await silent.PushAsync("atproto", form => form["prompt"] = "none")).Body.GetProperty("request_uri").GetString()!;
        using var answer = await silent.OpenAsync(uri);
        await Assert.That(answer.Headers.Location!.Query).Contains("error=login_required");
    }

    [Test]
    public async Task ARequestThatBreaksTheRulesIsRefused()
    {
        using var http = Http();
        using var app = new OAuthTestClient(http, App, Callback);
        async Task IsAsync(string error, Action<Dictionary<string, string>> change, string scope = "atproto")
        {
            app.Verifier = OAuthTestClient.NewId();
            await Assert.That(await ErrorAsync(app.PushAsync(scope, change))).IsEqualTo(error);
        }

        await IsAsync("invalid_request", form => form["redirect_uri"] = "https://evil.example/callback");
        await IsAsync("invalid_request", form => form["redirect_uri"] = Callback + "?extra=1");
        await IsAsync("invalid_request", form => form.Remove("state"));
        await IsAsync("invalid_request", form => form.Remove("code_challenge"));
        await IsAsync("invalid_request", form => form["code_challenge_method"] = "plain");
        await IsAsync("invalid_request", form => form["response_mode"] = "form_post");
        await IsAsync("unsupported_response_type", form => form["response_type"] = "token");
        await IsAsync("invalid_scope", form => form["scope"] = "repo:com.example.post");
        await IsAsync("invalid_scope", form => form["scope"] = "atproto repo:*");
        await IsAsync("invalid_client_metadata", form => form["client_id"] = "https://unknown.example/client.json");
        await IsAsync("invalid_client_metadata", form => form["client_id"] = "https://app.example:8443/client.json");
        await IsAsync("invalid_client_metadata", form => form["client_id"] = "http://app.example/client.json");
        await IsAsync("invalid_client_metadata", form => form["client_id"] = "https://127.0.0.1/client.json");

        await app.PushAsync("atproto");
        await Assert.That(await ErrorAsync(app.PushAsync("atproto"))).IsEqualTo("invalid_request").Because("a challenge works once");
        await Assert.That(await ErrorAsync(app.PostAsync("/oauth/par", [], "nonsense"))).IsEqualTo("invalid_dpop_proof");
        using var direct = await http.GetAsync($"/oauth/authorize?client_id={App}&redirect_uri={Callback}&response_type=code&scope=atproto&code_challenge=x&code_challenge_method=S256");
        await Assert.That(direct.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task ACodeWorksOnceForTheAppThatAsked()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        var code = await app.CodeAsync(account, "atproto");

        await Assert.That(await ErrorAsync(app.RedeemAsync(code, form => form["client_id"] = "https://other.example/client.json"))).IsEqualTo("invalid_grant");
        await Assert.That(await ErrorAsync(app.RedeemAsync(code, form => form["redirect_uri"] = "https://app.example/other"))).IsEqualTo("invalid_grant");
        await Assert.That(await ErrorAsync(app.RedeemAsync(code, form => form["code_verifier"] = "wrong"))).IsEqualTo("invalid_grant");
        using (var thief = new OAuthTestClient(http, App, Callback) { Verifier = app.Verifier })
            await Assert.That(await ErrorAsync(thief.RedeemAsync(code))).IsEqualTo("invalid_grant").Because("another key");

        await Assert.That((await app.RedeemAsync(code)).Status).IsEqualTo(HttpStatusCode.OK);
        await OkAsync(await app.CallAsync("com.atproto.server.getSession"));
        await Assert.That(await ErrorAsync(app.RedeemAsync(code))).IsEqualTo("invalid_grant");
        await RefusedAsync(await app.CallAsync("com.atproto.server.getSession"), HttpStatusCode.Unauthorized, "InvalidToken");
    }

    [Test]
    public async Task ManyExchangesOfOneCodeGiveOneSessionAtMost()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        var code = await app.CodeAsync(account, "atproto");
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = app.Verifier, ["redirect_uri"] = Callback };
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => app.PostAsync("/oauth/token", form, app.Proof("POST", "/oauth/token"))));
        await Assert.That(answers.Count(answer => answer.Status == HttpStatusCode.OK)).IsLessThanOrEqualTo(1);
    }

    [Test]
    public async Task AReusedRefreshTokenEndsTheSession()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        await app.SignInAsync(account, "atproto");
        var old = app.Refresh!;
        using (var thief = new OAuthTestClient(http, App, Callback))
            await Assert.That(await ErrorAsync(thief.RenewAsync(old))).IsEqualTo("invalid_grant").Because("another key");

        await Assert.That((await app.RenewAsync()).Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await ErrorAsync(app.RenewAsync(old))).IsEqualTo("invalid_grant");
        await Assert.That(await ErrorAsync(app.RenewAsync())).IsEqualTo("invalid_grant");
        await RefusedAsync(await app.CallAsync("com.atproto.server.getSession"), HttpStatusCode.Unauthorized, "InvalidToken");
    }

    [Test]
    public async Task AProofIsGoodForOneRequest()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        await app.SignInAsync(account, "atproto");
        const string session = "com.atproto.server.getSession";
        string Make(Action<Dictionary<string, object>>? change = null, ECDsa? key = null) => app.Proof("GET", "/xrpc/" + session, app.Access, change, key);

        var good = Make();
        await OkAsync(await app.CallAsync(session, proof: good));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (proof, error) in new[]
        {
            (good, "invalid_dpop_proof"), (Make(claims => claims["htm"] = "POST"), "invalid_dpop_proof"),
            (Make(claims => claims["htu"] = OAuthTestClient.Server + "/xrpc/com.atproto.server.deleteAccount"), "invalid_dpop_proof"),
            (Make(claims => claims["iat"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds()), "invalid_dpop_proof"),
            (Make(claims => claims.Remove("ath")), "invalid_dpop_proof"), (Make(claims => claims["ath"] = "x"), "invalid_dpop_proof"),
            (Make(claims => claims.Remove("jti")), "invalid_dpop_proof"), (Make(claims => claims.Remove("nonce")), "use_dpop_nonce"),
            (Make(claims => claims["nonce"] = "made-up"), "use_dpop_nonce"), (Make(key: other), "InvalidToken"), (good[..^4] + "AAAA", "invalid_dpop_proof"), ("a.b.c", "invalid_dpop_proof")
        })
        {
            using var refused = await app.CallAsync(session, proof: proof);
            await Assert.That(refused.Headers.WwwAuthenticate.ToString()).StartsWith("DPoP ");
            await Assert.That(refused.Headers.Contains("DPoP-Nonce")).IsTrue();
            await RefusedAsync(refused, HttpStatusCode.Unauthorized, error);
        }

        using var bearer = new HttpRequestMessage(HttpMethod.Get, "/xrpc/" + session);
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", app.Access);
        using var asBearer = await http.SendAsync(bearer);
        await Assert.That(asBearer.IsSuccessStatusCode).IsFalse();
    }

    [Test]
    public async Task AnAppWithAKeyMustKeepUsingIt()
    {
        const string id = "https://keyed.example/client.json";
        using var http = Http();
        using var secret = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var metadata = AppDirectory.Metadata(id, "https://keyed.example/callback", "atproto");
        metadata["token_endpoint_auth_method"] = "private_key_jwt";
        metadata["token_endpoint_auth_signing_alg"] = "ES256";
        metadata["jwks"] = new { keys = new[] { OAuthTestClient.Jwk(secret, "one"), OAuthTestClient.Jwk(second, "two") } };
        Apps.Documents[id] = metadata;

        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, id, "https://keyed.example/callback");
        await Assert.That(await ErrorAsync(app.PushAsync("atproto"))).IsEqualTo("invalid_client");
        app.Secret = ("one", second);
        await Assert.That(await ErrorAsync(app.PushAsync("atproto"))).IsEqualTo("invalid_client").Because("signed with another key");
        app.Secret = ("one", secret);
        await Assert.That(await ErrorAsync(app.PushAsync("atproto", form => form["client_assertion"] = app.Assertion(secret, "one", "https://elsewhere.example")))).IsEqualTo("invalid_client");

        await app.SignInAsync(account, "atproto");
        await Assert.That((await app.RenewAsync()).Status).IsEqualTo(HttpStatusCode.OK);

        var repeated = new Dictionary<string, string> { ["token"] = "x", ["client_assertion"] = app.Assertion(secret, "one"), ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer" };
        await Assert.That((await app.PostAsync("/oauth/revoke", repeated)).Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await ErrorAsync(app.PostAsync("/oauth/revoke", repeated))).IsEqualTo("invalid_client").Because("an assertion works once");

        app.Secret = ("two", second);
        await Assert.That(await ErrorAsync(app.RenewAsync())).IsEqualTo("invalid_grant").Because("the session is bound to the first key");
        app.Secret = ("one", secret);
        await Assert.That(await ErrorAsync(app.RenewAsync())).IsEqualTo("invalid_grant").Because("and has ended");
    }

    [Test]
    public async Task AnAppUnderDevelopmentUsesLocalhost()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        var id = "http://localhost?redirect_uri=" + Uri.EscapeDataString("http://127.0.0.1/callback") + "&scope=" + Uri.EscapeDataString("atproto transition:generic");
        using var app = new OAuthTestClient(http, id, "http://127.0.0.1:49152/callback");
        await app.SignInAsync(account, "atproto transition:generic");
        await OkAsync(await WriteAsync(app, account, "com.example.anything"));

        using (var plain = new OAuthTestClient(http, "http://localhost", "http://127.0.0.1:8080/"))
            await plain.SignInAsync(account, "atproto");

        foreach (var redirect in new[] { "http://127.0.0.1:49152/other", "http://localhost/callback", "https://evil.example/callback" })
        {
            using var wrong = new OAuthTestClient(http, id, redirect);
            await Assert.That(await ErrorAsync(wrong.PushAsync("atproto"))).IsEqualTo("invalid_request").Because(redirect);
        }
    }

    [Test]
    public async Task ChangingThePasswordEndsEverySession()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        await app.SignInAsync(account, "atproto");
        using (var scope = Factory.Value.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AccountRepository>().UpdatePasswordAsync(account.Did, "another-password-1");
        await RefusedAsync(await app.CallAsync("com.atproto.server.getSession"), HttpStatusCode.Unauthorized, "InvalidToken");
        await Assert.That(await ErrorAsync(app.RenewAsync())).IsEqualTo("invalid_grant");
    }

    [Test]
    public async Task RecordsNeedTheCollectionAndTheAction()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        await app.SignInAsync(account, "atproto repo:com.example.post repo:com.example.note?action=create");
        await OkAsync(await WriteAsync(app, account, "com.example.post", "one"));
        await OkAsync(await WriteAsync(app, account, "com.example.note", "one"));
        await RefusedAsync(await WriteAsync(app, account, "com.example.other"), HttpStatusCode.Forbidden, "ScopeMissing");

        object Put(string collection, string rkey) => new { repo = account.Did, collection, rkey, record = Record(collection) };
        await OkAsync(await app.CallAsync("com.atproto.repo.putRecord", Put("com.example.post", "one")));
        await OkAsync(await app.CallAsync("com.atproto.repo.putRecord", Put("com.example.note", "two")));
        await RefusedAsync(await app.CallAsync("com.atproto.repo.putRecord", Put("com.example.note", "one")), HttpStatusCode.Forbidden, "ScopeMissing");
        await RefusedAsync(await app.CallAsync("com.atproto.repo.deleteRecord", new { repo = account.Did, collection = "com.example.note", rkey = "one" }), HttpStatusCode.Forbidden, "ScopeMissing");

        object Create(string collection) => new Dictionary<string, object>
        {
            ["$type"] = "com.atproto.repo.applyWrites#create", ["collection"] = collection, ["rkey"] = "batch", ["value"] = Record(collection)
        };
        await RefusedAsync(await app.CallAsync("com.atproto.repo.applyWrites", new { repo = account.Did, writes = new[] { Create("com.example.post"), Create("com.example.other") } }),
            HttpStatusCode.Forbidden, "ScopeMissing");
        using var nothing = await http.GetAsync($"/xrpc/com.atproto.repo.getRecord?repo={account.Did}&collection=com.example.post&rkey=batch");
        await Assert.That(nothing.IsSuccessStatusCode).IsFalse().Because("one refused write refuses the batch");
        await OkAsync(await app.CallAsync("com.atproto.repo.deleteRecord", new { repo = account.Did, collection = "com.example.post", rkey = "one" }));
    }

    [Test]
    public async Task FilesEmailAndServiceTokensNeedTheirPermission()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        await app.SignInAsync(account, "atproto blob:image/* rpc:com.example.read?aud=*");
        async Task<HttpResponseMessage> UploadAsync(string type, byte[] data)
        {
            var file = new ByteArrayContent(data);
            file.Headers.ContentType = new MediaTypeHeaderValue(type);
            return await app.CallAsync("com.atproto.repo.uploadBlob", content: file);
        }

        byte[] png = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0];
        await OkAsync(await UploadAsync("image/png", png));
        await RefusedAsync(await UploadAsync("text/html", "<p>no</p>"u8.ToArray()), HttpStatusCode.Forbidden, "ScopeMissing");

        using (var session = await app.CallAsync("com.atproto.server.getSession"))
        {
            var body = await AuthTestHelper.ReadJsonAsync(session);
            await Assert.That(body.TryGetProperty("email", out _)).IsFalse();
        }

        async Task<HttpResponseMessage> TokenAsync(string aud, string? lxm)
        {
            var query = "?aud=" + Uri.EscapeDataString(aud);
            if (lxm is not null)
                query += "&lxm=" + lxm;
            return await app.CallAsync("com.atproto.server.getServiceAuth", query: query);
        }

        await OkAsync(await TokenAsync("did:web:api.example", "com.example.read"));
        await RefusedAsync(await TokenAsync("did:web:api.example", "com.example.write"), HttpStatusCode.Forbidden, "ScopeMissing");
        await RefusedAsync(await TokenAsync("did:web:api.example", null), HttpStatusCode.Forbidden, "ScopeMissing");
        await RefusedAsync(await app.CallAsync("app.bsky.feed.getTimeline", proxy: Appview), HttpStatusCode.Forbidden, "ScopeMissing");

        using var broad = new OAuthTestClient(http, App, Callback);
        await broad.SignInAsync(account, "atproto transition:generic transition:email");
        using (var session = await broad.CallAsync("com.atproto.server.getSession"))
            await Assert.That((await AuthTestHelper.ReadJsonAsync(session)).GetProperty("email").GetString()).IsEqualTo(account.Email);
        await RefusedAsync(await broad.CallAsync("com.atproto.server.getServiceAuth", query: "?aud=did:web:chat.example&lxm=chat.bsky.convo.listConvos"), HttpStatusCode.Forbidden, "ScopeMissing");
        await RefusedAsync(await broad.CallAsync("com.atproto.identity.updateHandle", new { handle = "x.test" }), HttpStatusCode.Forbidden, "ScopeMissing");
    }

    // Every method that takes a session, called by an app that was only told who the person is.
    [Test]
    public async Task ASessionWithoutPermissionsOnlyReadsItself()
    {
        using var http = Http();
        var account = await AccountHelper.CreateAccountAsync(http);
        using var app = new OAuthTestClient(http, App, Callback);
        await app.SignInAsync(account, "atproto");

        // The body says what is asked for, so these need one that is well formed.
        var bodies = new Dictionary<string, object>
        {
            ["com.atproto.repo.createRecord"] = new { repo = account.Did, collection = "com.example.post", record = Record("com.example.post") },
            ["com.atproto.repo.putRecord"] = new { repo = account.Did, collection = "com.example.post", rkey = "a", record = Record("com.example.post") },
            ["com.atproto.repo.deleteRecord"] = new { repo = account.Did, collection = "com.example.post", rkey = "a" },
            ["com.atproto.repo.applyWrites"] = new { repo = account.Did, writes = new[] { new Dictionary<string, object> { ["$type"] = "com.atproto.repo.applyWrites#delete", ["collection"] = "com.example.post", ["rkey"] = "a" } } },
            ["africa.bsky.setAccountProfile"] = new { }, ["app.bsky.actor.putPreferences"] = new { preferences = Array.Empty<object>() },
            ["app.bsky.notification.registerPush"] = new { serviceDid = "did:web:appview.bsky.social", token = "t", platform = "web", appId = "a" },
            ["org.atgrp.requestJoin"] = new { group = account.Did }, ["org.atgrp.cancelJoinRequest"] = new { group = account.Did }, ["org.atgrp.leaveGroup"] = new { group = account.Did },
            ["org.atgrp.denyJoinRequest"] = new { member = account.Did }
        };
        var endpoints = Factory.Value.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText!.TrimStart('/').StartsWith("xrpc/", StringComparison.Ordinal))
            .Where(endpoint => endpoint.Metadata.Any(item => item is AccessStandardAttribute or AccessFullAttribute or AccessPrivilegedAttribute or OptionalAccessStandardAttribute) ||
                bodies.ContainsKey(endpoint.RoutePattern.RawText!.TrimStart('/')[5..]))
            .Select(endpoint => (Name: endpoint.RoutePattern.RawText!.TrimStart('/')[5..], Verb: endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0]))
            .Select(item => (Name: item.Name.Replace("{nsid}", "app.bsky.unlisted.method"), item.Verb)).ToArray();
        await Assert.That(endpoints.Length).IsGreaterThan(80);

        var open = new List<string>();
        foreach (var (name, verb) in endpoints)
        {
            var proxy = Appview;
            if (name.StartsWith("org.atgrp."))
                proxy = "did:web:localhost#atgrp";
            using var response = await app.CallAsync(name, verb == "POST" ? bodies.GetValueOrDefault(name, new { }) : null, proxy: proxy, verb: new HttpMethod(verb));
            var text = await response.Content.ReadAsStringAsync();
            if (response.StatusCode != HttpStatusCode.Forbidden || !text.Contains("ScopeMissing"))
                open.Add($"{verb} {name} {(int)response.StatusCode} {text[..Math.Min(90, text.Length)]}");
        }

        // The space methods answer in their own words once they know the space; SpaceAuthorityEndpointTests covers those.
        var outside = open.Where(line => !line.Contains(" com.atproto.space.") && !line.Contains(" com.atproto.memberspace.")).ToArray();
        await Assert.That(string.Join('\n', outside)).StartsWith("GET com.atproto.server.getSession 200").And.DoesNotContain("\n");
        await Assert.That(open.Where(line => line.Split(' ')[2].StartsWith('2')).Select(line => line.Split(' ')[1])).IsEquivalentTo(new[] { "com.atproto.server.getSession" });
    }

    [Test]
    public async Task ARepoIsImportedOnlyByItsOwnAccount()
    {
        using var http = Http();
        var (attacker, victim) = (await AccountHelper.CreateAccountAsync(http), await AccountHelper.CreateAccountAsync(http));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.repo.importRepo") { Content = new ByteArrayContent([1, 2, 3]) };
        request.Headers.Add("x-atproto-did", victim.Did);
        request.WithAuth("Bearer " + attacker.AccessJwt);
        await RefusedAsync(await http.SendAsync(request), HttpStatusCode.Forbidden, "Forbidden");
    }

    [Test]
    public async Task ABrowserMayReadTheNonce()
    {
        using var http = Http();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/par") { Content = new FormUrlEncodedContent([]) };
        request.Headers.Add("Origin", "https://app.example");
        using var response = await http.SendAsync(request);
        await Assert.That(string.Join(',', response.Headers.GetValues("Access-Control-Expose-Headers"))).Contains("DPoP-Nonce");
    }

    [Test]
    [Arguments("repo:com.example.post", true)]
    [Arguments("repo:*?action=delete", true)]
    [Arguments("repo?collection=com.example.a&collection=com.example.b", true)]
    [Arguments("repo:com.example.*", false)]
    [Arguments("repo:com.example.a?collection=com.example.b", false)]
    [Arguments("repo:com.example.a?action=read", false)]
    [Arguments("repo:com.example.a?action=create&action=create", false)]
    [Arguments("repo:com.example.a?surprise=1", false)]
    [Arguments("repo", false)]
    [Arguments("rpc?lxm=*&aud=did:web:api.example.com%23svc_appview", true)]
    [Arguments("rpc:com.example.read?aud=*", true)]
    [Arguments("rpc:*?aud=*", false)]
    [Arguments("rpc:com.example.read", false)]
    [Arguments("rpc:com.example.read?aud=did:web:api.example.com", false)]
    [Arguments("blob:*/*", true)]
    [Arguments("blob?accept=video/*&accept=text/html", true)]
    [Arguments("blob:*/png", false)]
    [Arguments("blob:image", false)]
    [Arguments("account:email", true)]
    [Arguments("account:repo?action=manage", true)]
    [Arguments("account:*", false)]
    [Arguments("identity:*", true)]
    [Arguments("identity:handle", true)]
    [Arguments("identity:keys", false)]
    public async Task PermissionsFollowTheGrammar(string scope, bool valid) => await Assert.That(OAuthPermission.Parse(scope) is not null).IsEqualTo(valid);

    private static object Record(string collection) => new Dictionary<string, object> { ["$type"] = collection, ["text"] = "hello", ["createdAt"] = DateTime.UtcNow.ToString("O") };

    private static Task<HttpResponseMessage> WriteAsync(OAuthTestClient app, AccountInfo account, string collection, string? rkey = null) =>
        app.CallAsync("com.atproto.repo.createRecord", new { repo = account.Did, collection, rkey, record = Record(collection) });

    private static async Task OkAsync(HttpResponseMessage response)
    {
        using (response)
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await response.Content.ReadAsStringAsync());
    }

    private static async Task RefusedAsync(HttpResponseMessage response, HttpStatusCode status, string error)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            await Assert.That(response.StatusCode).IsEqualTo(status).Because(text);
            await Assert.That(text).Contains(error);
        }
    }

    private static async Task<string?> ErrorAsync(Task<(HttpStatusCode Status, JsonElement Body)> call)
    {
        var (_, body) = await call;
        if (body.TryGetProperty("error", out var error))
            return error.GetString();
        return null;
    }
}
