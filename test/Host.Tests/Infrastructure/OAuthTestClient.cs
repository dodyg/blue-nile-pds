using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Host.Services.OAuth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BlueNilePds.Host.Tests.Infrastructure;

/// <summary>Serves the client metadata of made-up apps.</summary>
public sealed class AppDirectory : HttpMessageHandler
{
    public Dictionary<string, object> Documents { get; } = [];
    /// <summary>Other servers that run in this process, by host name.</summary>
    public Dictionary<string, WebApplicationFactory<Program>> Hosts { get; } = [];

    private static HttpRequestMessage Copy(HttpRequestMessage request)
    {
        var copy = new HttpRequestMessage(request.Method, request.RequestUri!.PathAndQuery) { Content = request.Content };
        foreach (var header in request.Headers)
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return copy;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Hosts.TryGetValue(request.RequestUri!.Host, out var host))
            return host.CreateClient(new() { AllowAutoRedirect = false }).SendAsync(Copy(request), cancellationToken);
        if (Documents.TryGetValue(request.RequestUri!.AbsoluteUri, out var document))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(document) });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public WebApplicationFactory<Program> Attach(TestWebAppFactory factory, Action<IServiceCollection>? more = null) => factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.RemoveAll<PublicMetadataClient>();
        services.AddSingleton(_ => new PublicMetadataClient(new HttpClient(this, disposeHandler: false)));
        more?.Invoke(services);
    }));

    public static Dictionary<string, object> Metadata(string id, string redirect, string scope) => new()
    {
        ["client_id"] = id, ["client_name"] = "A Famous App", ["application_type"] = "web", ["grant_types"] = new[] { "authorization_code", "refresh_token" },
        ["response_types"] = new[] { "code" }, ["scope"] = scope, ["redirect_uris"] = new[] { redirect }, ["dpop_bound_access_tokens"] = true, ["token_endpoint_auth_method"] = "none"
    };
}

/// <summary>An app: it signs its own proofs and follows the flow, and each step can be bent to test what the server refuses.</summary>
public sealed class OAuthTestClient(HttpClient http, string clientId, string redirect) : IDisposable
{
    public const string Server = "http://localhost:2583";
    public string Address { get; init; } = Server;
    public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public (string Kid, ECDsa Key)? Secret { get; set; }
    public string? Nonce { get; set; }
    public string Verifier { get; set; } = NewId();
    public string State { get; } = NewId();
    public string? Access { get; private set; }
    public string? Refresh { get; private set; }

    public static string NewId() => B64(RandomNumberGenerator.GetBytes(32));
    private static string B64(byte[] data) => WebEncoders.Base64UrlEncode(data);
    private static string Sha(string text) => B64(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string Sign(ECDsa key, object header, object claims)
    {
        var text = B64(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + B64(JsonSerializer.SerializeToUtf8Bytes(claims));
        return text + "." + B64(key.SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256));
    }

    public static Dictionary<string, object> Jwk(ECDsa key, string? kid = null)
    {
        var point = key.ExportParameters(false).Q;
        var jwk = new Dictionary<string, object> { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = B64(point.X!), ["y"] = B64(point.Y!) };
        if (kid is not null)
            jwk["kid"] = kid;
        return jwk;
    }

    public string Proof(string method, string path, string? token = null, Action<Dictionary<string, object>>? change = null, ECDsa? key = null)
    {
        key ??= Key;
        var claims = new Dictionary<string, object> { ["jti"] = NewId(), ["htm"] = method, ["htu"] = Address + path, ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        if (Nonce is not null)
            claims["nonce"] = Nonce;
        if (token is not null)
            claims["ath"] = Sha(token);
        change?.Invoke(claims);
        return Sign(key, new { typ = "dpop+jwt", alg = "ES256", jwk = Jwk(key) }, claims);
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, Dictionary<string, string> form, string? proof = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            var fields = new Dictionary<string, string>(form);
            fields.TryAdd("client_id", clientId);
            if (Secret is { } secret && !fields.ContainsKey("client_assertion"))
            {
                fields["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
                fields["client_assertion"] = Assertion(secret.Key, secret.Kid);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
            request.Headers.Add("DPoP", proof ?? Proof("POST", path));
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            await Assert.That(response.Headers.Contains("DPoP-Nonce")).IsTrue().Because($"{(int)response.StatusCode} {text}");
            Nonce = response.Headers.GetValues("DPoP-Nonce").Single();
            var body = JsonDocument.Parse(text).RootElement;
            if (attempt == 0 && proof is null && body.TryGetProperty("error", out var error) && error.GetString() == "use_dpop_nonce")
                continue;
            return (response.StatusCode, body);
        }
    }

    public string Assertion(ECDsa key, string kid, string? audience = null) => Sign(key, new { typ = "JWT", alg = "ES256", kid },
        new { iss = clientId, sub = clientId, aud = audience ?? Address, jti = NewId(), iat = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });

    public async Task<(HttpStatusCode Status, JsonElement Body)> PushAsync(string scope, Action<Dictionary<string, string>>? change = null, string? hint = null)
    {
        var form = new Dictionary<string, string>
        {
            ["response_type"] = "code", ["redirect_uri"] = redirect, ["scope"] = scope, ["state"] = State, ["code_challenge"] = Sha(Verifier), ["code_challenge_method"] = "S256"
        };
        if (hint is not null)
            form["login_hint"] = hint;
        change?.Invoke(form);
        return await PostAsync("/oauth/par", form);
    }

    public Task<HttpResponseMessage> OpenAsync(string requestUri) =>
        http.GetAsync($"/oauth/authorize?client_id={Uri.EscapeDataString(clientId)}&request_uri={Uri.EscapeDataString(requestUri)}");

    public Task<HttpResponseMessage> DecideAsync(string requestUri, string identifier, string password, string decision = "approve") =>
        http.PostAsync("/oauth/authorize/consent", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["request_uri"] = requestUri, ["identifier"] = identifier, ["password"] = password, ["decision"] = decision
        }));

    /// <summary>One step of the pages a group's member goes through.</summary>
    public Task<HttpResponseMessage> PostPageAsync(string path, params (string Name, string Value)[] fields) =>
        http.PostAsync(path, new FormUrlEncodedContent(fields.Append(("client_id", clientId)).Select(field => KeyValuePair.Create(field.Item1, field.Item2))));

    public static string Ticket(string html) => System.Text.RegularExpressions.Regex.Match(html, "name=\"ticket\" value=\"([^\"]+)\"").Groups[1].Value;

    /// <summary>Signs a member in and approves for the group.</summary>
    public async Task<JsonElement> SignInAsMemberAsync(string group, AccountInfo member, string scope)
    {
        var (status, body) = await PushAsync(scope, hint: group);
        await Assert.That(status).IsEqualTo(HttpStatusCode.Created).Because(body.GetRawText());
        var uri = body.GetProperty("request_uri").GetString()!;
        using var page = await PostPageAsync("/oauth/authorize/member", ("request_uri", uri), ("identifier", member.Handle), ("password", member.Password!));
        var html = await page.Content.ReadAsStringAsync();
        await Assert.That(page.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(html);
        return await ApproveAsync(uri, Ticket(html));
    }

    public async Task<JsonElement> ApproveAsync(string uri, string ticket)
    {
        using var decided = await PostPageAsync("/oauth/authorize/consent", ("request_uri", uri), ("ticket", ticket), ("decision", "approve"));
        await Assert.That(decided.StatusCode).IsEqualTo(HttpStatusCode.SeeOther).Because(await decided.Content.ReadAsStringAsync());
        var (status, body) = await RedeemAsync(QueryHelpers.ParseQuery(decided.Headers.Location!.Query)["code"].ToString());
        await Assert.That(status).IsEqualTo(HttpStatusCode.OK).Because(body.GetRawText());
        return body;
    }

    public async Task<string> CodeAsync(AccountInfo account, string scope, Action<Dictionary<string, string>>? change = null)
    {
        var (status, body) = await PushAsync(scope, change);
        await Assert.That(status).IsEqualTo(HttpStatusCode.Created).Because(body.GetRawText());
        using var decided = await DecideAsync(body.GetProperty("request_uri").GetString()!, account.Handle, account.Password!);
        await Assert.That(decided.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        var fields = QueryHelpers.ParseQuery(decided.Headers.Location!.Query);
        await Assert.That(fields["state"].ToString()).IsEqualTo(State);
        await Assert.That(fields["iss"].ToString()).IsEqualTo(Address);
        return fields["code"].ToString();
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> RedeemAsync(string code, Action<Dictionary<string, string>>? change = null)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = Verifier, ["redirect_uri"] = redirect };
        change?.Invoke(form);
        return Keep(await PostAsync("/oauth/token", form));
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> RenewAsync(string? token = null) =>
        Keep(await PostAsync("/oauth/token", new() { ["grant_type"] = "refresh_token", ["refresh_token"] = token ?? Refresh! }));

    public async Task<JsonElement> SignInAsync(AccountInfo account, string scope)
    {
        var (status, body) = await RedeemAsync(await CodeAsync(account, scope));
        await Assert.That(status).IsEqualTo(HttpStatusCode.OK).Because(body.GetRawText());
        return body;
    }

    private (HttpStatusCode, JsonElement) Keep((HttpStatusCode Status, JsonElement Body) answer)
    {
        if (answer.Status == HttpStatusCode.OK)
        {
            Access = answer.Body.GetProperty("access_token").GetString();
            Refresh = answer.Body.GetProperty("refresh_token").GetString();
        }

        return answer;
    }

    public async Task<HttpResponseMessage> CallAsync(string method, object? body = null, string? query = null, string? proof = null, HttpContent? content = null, string? proxy = null, HttpMethod? verb = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            verb ??= body is null && content is null ? HttpMethod.Get : HttpMethod.Post;
            using var request = new HttpRequestMessage(verb, "/xrpc/" + method + query);
            request.Content = content;
            if (body is not null)
                request.Content = JsonContent.Create(body);
            if (proxy is not null)
                request.Headers.Add("atproto-proxy", proxy);
            request.Headers.Authorization = new AuthenticationHeaderValue("DPoP", Access);
            request.Headers.Add("DPoP", proof ?? Proof(verb.Method, "/xrpc/" + method, Access));
            var response = await http.SendAsync(request);
            if (response.Headers.TryGetValues("DPoP-Nonce", out var nonce))
                Nonce = nonce.Single();
            if (attempt > 0 || proof is not null || content is not null || !response.Headers.WwwAuthenticate.ToString().Contains("use_dpop_nonce"))
                return response;
        }
    }

    public void Dispose() => Key.Dispose();
}
