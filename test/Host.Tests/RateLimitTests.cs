using System.Net;
using System.Net.Http.Json;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BlueNilePds.Host.Tests;

// The limits count per minute, so these can't share the machine with everything else.
[NotInParallel]
public class RateLimitTests
{
    private const string Proxy = "172.30.0.10";

    [Test]
    public async Task GuessingAPasswordStopsTheGuesserAndNotTheOwner()
    {
        using var factory = new AddressFactory();
        using var client = factory.CreateClient();
        var owner = await AccountHelper.CreateAccountAsync(client);
        async Task<HttpStatusCode> TryAsync(string identifier, string password, string address)
        {
            using var response = await SignInAsync(client, identifier, password, address);
            return response.StatusCode;
        }

        // Every name of the account counts as one, and a right password in between doesn't use the allowance up.
        var names = new[] { owner.Handle, owner.Did, owner.Email!, owner.Handle.ToUpperInvariant() };
        for (var count = 0; count < PasswordAttempts.PerAddress; count++)
            await Assert.That(await TryAsync(names[count % names.Length], "wrong", "203.0.113.1")).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await TryAsync(owner.Handle, owner.Password!, "203.0.113.1")).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(await TryAsync("someone-else.test", "wrong", "203.0.113.1")).IsEqualTo(HttpStatusCode.Unauthorized);
        for (var count = 0; count < PasswordAttempts.PerAddress + 2; count++)
            await Assert.That(await TryAsync(owner.Handle, owner.Password!, "203.0.113.2")).IsEqualTo(HttpStatusCode.OK);

        // From many addresses, each gets less, and the owner still gets in.
        for (var count = PasswordAttempts.PerAddress; count < PasswordAttempts.Attack; count++)
            await TryAsync(owner.Handle, "wrong", "198.51.100." + count);
        for (var count = 0; count < PasswordAttempts.PerAddressUnderAttack; count++)
            await Assert.That(await TryAsync(owner.Handle, "wrong", "192.0.2.1")).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await TryAsync(owner.Handle, "wrong", "192.0.2.1")).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(await TryAsync(owner.Handle, owner.Password!, "203.0.113.2")).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await TryAsync(owner.Handle, owner.Password!, "192.0.2.2")).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task GuessingBehindAProxyDoesNotLockTheOwnerOut()
    {
        using var factory = new AddressFactory();
        using var client = factory.CreateClient();
        var owner = await AccountHelper.CreateAccountAsync(client);
        for (var count = 0; count < PasswordAttempts.PerAddress + 2; count++)
        {
            using var response = await SignInAsync(client, owner.Handle, "wrong", Proxy, "203.0.113.1");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        }
        using var own = await SignInAsync(client, owner.Handle, owner.Password!, Proxy, "203.0.113.2");
        await Assert.That(own.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task EveryLimitAnEndpointNamesExists()
    {
        using var factory = new AddressFactory();
        using var client = factory.CreateClient();
        var limited = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(endpoint => (Endpoint: endpoint, Policy: endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName))
            .Where(item => item.Policy is not null).DistinctBy(item => item.Policy).ToArray();
        await Assert.That(limited.Select(item => item.Policy!)).IsEquivalentTo(new[] { "auth-sensitive", "repo-write", RateLimitExtensions.RepoImport });
        foreach (var (endpoint, policy) in limited)
        {
            var method = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0];
            using var request = new HttpRequestMessage(new(method), endpoint.RoutePattern.RawText) { Content = JsonContent.Create(new { }) };
            using var response = await client.SendAsync(request);
            await Assert.That((int)response.StatusCode).IsBetween(400, 499).Because($"{policy} on {endpoint.RoutePattern.RawText}");
        }
    }

    [Test]
    public async Task ImportsWorkWithLimitsOnAndAreLimited()
    {
        using var factory = new AddressFactory();
        // Following redirects would hold each request back until its whole body is there.
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var account = await AccountHelper.CreateAccountAsync(client);
        var archive = await client.GetByteArrayAsync("/xrpc/com.atproto.sync.getRepo?did=" + account.Did);
        using (var deactivated = await PostAsync("com.atproto.server.deactivateAccount", JsonContent.Create(new { }), "203.0.113.1"))
            deactivated.EnsureSuccessStatusCode();

        for (var count = 0; count < 10; count++)
        {
            using var imported = await PostAsync("com.atproto.repo.importRepo", new ByteArrayContent(archive), "203.0.113.1");
            await Assert.That(imported.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await imported.Content.ReadAsStringAsync());
        }
        using (var refused = await PostAsync("com.atproto.repo.importRepo", new ByteArrayContent(archive), "203.0.113.1"))
            await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);

        // Two from one address, and four in all, while the others still send their file.
        var before = factory.Imports;
        var rest = new TaskCompletionSource();
        var first = new[] { new WaitingContent(archive, rest.Task), new WaitingContent(archive, rest.Task), new WaitingContent(archive, rest.Task), new WaitingContent(archive, rest.Task) };
        var running = first.Select((content, index) => PostAsync("com.atproto.repo.importRepo", content, $"203.0.113.{2 + index / 2}")).ToArray();
        await factory.WaitForImportsAsync(before + 4);
        foreach (var address in new[] { "203.0.113.2", "203.0.113.4" })
        {
            using var refused = await PostAsync("com.atproto.repo.importRepo", new ByteArrayContent(archive), address);
            await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        }
        rest.SetResult();
        foreach (var response in await Task.WhenAll(running))
        {
            using (response)
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await response.Content.ReadAsStringAsync());
        }
        using var next = await PostAsync("com.atproto.repo.importRepo", new ByteArrayContent(archive), "203.0.113.4");
        await Assert.That(next.StatusCode).IsEqualTo(HttpStatusCode.OK);

        async Task<HttpResponseMessage> PostAsync(string method, HttpContent content, string address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/" + method) { Content = content };
            request.Headers.Add(AddressFactory.Header, address);
            request.Headers.Authorization = new("Bearer", account.AccessJwt);
            return await client.SendAsync(request);
        }
    }

    private sealed class WaitingContent(byte[] bytes, Task rest) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(bytes.AsMemory(0, 10));
            await stream.FlushAsync();
            await rest;
            await stream.WriteAsync(bytes.AsMemory(10));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    [Test]
    public async Task AddressesOfOneIpv6NetworkCountAsOne()
    {
        using var factory = new AddressFactory();
        using var client = factory.CreateClient();
        var owner = await AccountHelper.CreateAccountAsync(client);
        for (var count = 0; count < PasswordAttempts.PerAddress; count++)
        {
            using var response = await SignInAsync(client, owner.Handle, "wrong", $"2001:db8:1:1:{count:x}::1");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        }
        using var same = await SignInAsync(client, owner.Handle, "wrong", "2001:db8:1:1:ffff::9");
        await Assert.That(same.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        using var other = await SignInAsync(client, owner.Handle, owner.Password!, "2001:db8:1:2::1");
        await Assert.That(other.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string identifier, string password, string address, string? forwarded = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/xrpc/com.atproto.server.createSession") { Content = JsonContent.Create(new { identifier, password }) };
        request.Headers.Add(AddressFactory.Header, address);
        if (forwarded is not null)
            request.Headers.Add("X-Forwarded-For", forwarded);
        return await client.SendAsync(request);
    }

    /// <summary>With rate limits on, and a header that says which address a connection comes from.</summary>
    private sealed class AddressFactory() : TestWebAppFactory(new Dictionary<string, string?>
    {
        ["Config:PDS_RATE_LIMITS_ENABLED"] = "true"
    }), IStartupFilter
    {
        public const string Header = "Test-Address";
        private int _imports;
        public int Imports => Volatile.Read(ref _imports);

        /// <summary>Waits until so many imports have passed the limits and are reading their body.</summary>
        public async Task WaitForImportsAsync(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (Imports < count)
                await Task.Delay(20, timeout.Token);
        }

        // An import raises this right before it reads its body.
        private sealed class CountedLimit(Action raised) : IHttpMaxRequestBodySizeFeature
        {
            public bool IsReadOnly => false;
            public long? MaxRequestBodySize { get => null; set => raised(); }
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(this));
            return base.CreateHost(builder);
        }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, rest) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[Header], out var address))
                    context.Connection.RemoteIpAddress = address;
                context.Features.Set<IHttpMaxRequestBodySizeFeature>(new CountedLimit(() => Interlocked.Increment(ref _imports)));
                return rest(context);
            });
            next(app);
        };
    }
}
