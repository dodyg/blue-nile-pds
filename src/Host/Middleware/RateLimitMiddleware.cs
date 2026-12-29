using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.Xrpc;
using Microsoft.AspNetCore.RateLimiting;

namespace BlueNilePds.Host.Middleware;

public static class RateLimitExtensions
{
    public const string RepoImport = "repo-import";

    public static IServiceCollection AddPdsRateLimiting(this IServiceCollection services, bool enabled, string? bypassKey, List<string> bypassIps)
    {
        if (!enabled)
        {
            return services;
        }

        var bypassNetworks = bypassIps
            .Select(ParseCidr)
            .OfType<(IPAddress Network, int PrefixLength)>()
            .ToList();

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.OnRejected = async (context, ct) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await context.HttpContext.Response.WriteAsync("Rate limit exceeded", ct);
            };

            // An import holds a whole repo in memory, so only a few run at once, and one client can't take every place.
            options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(context =>
                {
                    if (ShouldBypass(context, bypassKey, bypassNetworks))
                        return RateLimitPartition.GetNoLimiter("bypass");
                    return RateLimitPartition.GetSlidingWindowLimiter(GetClientIpPartition(context), _ => CreateSlidingWindowOptions(500));
                }),
                PartitionedRateLimiter.Create<HttpContext, string>(context => AtOnce(context, GetClientIpPartition(context), 2)),
                PartitionedRateLimiter.Create<HttpContext, string>(context => AtOnce(context, "imports", 4)));

            RateLimitPartition<string> AtOnce(HttpContext context, string partition, int imports)
            {
                if (context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName != RepoImport || ShouldBypass(context, bypassKey, bypassNetworks))
                    return RateLimitPartition.GetNoLimiter("other");
                return RateLimitPartition.GetConcurrencyLimiter(partition, _ => new ConcurrencyLimiterOptions { PermitLimit = imports, QueueLimit = 0 });
            }

            options.AddPolicy(RepoImport, context =>
            {
                if (ShouldBypass(context, bypassKey, bypassNetworks))
                    return RateLimitPartition.GetNoLimiter("bypass");
                return RateLimitPartition.GetSlidingWindowLimiter(GetClientIpPartition(context), _ => CreateSlidingWindowOptions(10));
            });

            options.AddPolicy("auth-sensitive", context =>
            {
                if (ShouldBypass(context, bypassKey, bypassNetworks))
                    return RateLimitPartition.GetNoLimiter("bypass");
                return RateLimitPartition.GetSlidingWindowLimiter(GetClientIpPartition(context), _ => CreateSlidingWindowOptions(30));
            });

            options.AddPolicy("repo-write", context =>
            {
                if (ShouldBypass(context, bypassKey, bypassNetworks))
                    return RateLimitPartition.GetNoLimiter("bypass");
                return RateLimitPartition.GetSlidingWindowLimiter(GetClientIpPartition(context), _ => CreateSlidingWindowOptions(100));
            });
        });

        return services;
    }

    internal static bool ShouldBypass(HttpContext context, ServerEnvironment environment) =>
        ShouldBypass(context, environment.PDS_RATE_LIMIT_BYPASS_KEY, environment.PDS_RATE_LIMIT_BYPASS_IPS.Select(ParseCidr).OfType<(IPAddress, int)>().ToList());

    private static bool ShouldBypass(HttpContext context, string? bypassKey, List<(IPAddress Network, int PrefixLength)> bypassNetworks)
    {
        if (!string.IsNullOrWhiteSpace(bypassKey))
        {
            var header = context.Request.Headers["x-ratelimit-bypass"].FirstOrDefault();
            if (header == bypassKey)
                return true;
        }

        var remoteIp = GetClientIp(context);
        if (remoteIp != null)
        {
            foreach (var (network, prefix) in bypassNetworks)
            {
                if (IsInNetwork(remoteIp, network, prefix))
                    return true;
            }
        }

        return false;
    }

    private static (IPAddress Network, int PrefixLength)? ParseCidr(string cidr)
    {
        var parts = cidr.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var network) || !int.TryParse(parts[1], out var prefix))
            return null;
        return (network, prefix);
    }

    private static bool IsInNetwork(IPAddress address, IPAddress network, int prefixLength)
    {
        var addrBytes = address.GetAddressBytes();
        var netBytes = network.GetAddressBytes();
        if (addrBytes.Length != netBytes.Length)
            return false;

        int bits = prefixLength;
        for (int i = 0; i < addrBytes.Length && bits > 0; i++)
        {
            int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
            if ((addrBytes[i] & mask) != (netBytes[i] & mask))
                return false;
            bits -= 8;
        }
        return true;
    }

    // A socket that takes both kinds of address shows an IPv4 one inside an IPv6 one.
    private static IPAddress? GetClientIp(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address?.IsIPv4MappedToIPv6 == true)
            return address.MapToIPv4();
        return address;
    }

    // One IPv6 customer usually has a whole /64, so its addresses count as one.
    internal static string GetClientIpPartition(HttpContext context)
    {
        var address = GetClientIp(context);
        if (address is null)
            return "unknown";
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address.ToString();

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>Whether the request came through a proxy. The real client is then unknown.</summary>
    internal static bool CameThroughProxy(HttpContext context) => context.Request.Headers.ContainsKey("X-Forwarded-For");

    private static SlidingWindowRateLimiterOptions CreateSlidingWindowOptions(int permitLimit) =>
        new()
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 4,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0
        };
}

/// <summary>
/// Limits wrong passwords for one account. Each address has its own allowance, which shrinks while the account is being guessed at from many
/// addresses but never reaches zero, so nobody can lock an owner out from somewhere else. Everyone behind a reverse proxy would share one
/// allowance, so there this limit isn't applied and only the ones per address hold.
/// </summary>
public sealed class PasswordAttempts(TimeProvider clock, ServerEnvironment environment, ILogger<PasswordAttempts> logger)
{
    public const int PerAddress = 10;
    public const int PerAddressUnderAttack = 3;
    public const int Attack = 50;
    public const int MaxIdentifier = 2048;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private readonly Dictionary<(string Account, string? Address), (int Count, DateTimeOffset Ends)> _counts = [];
    private DateTimeOffset _cleanAt;
    private int _warned;

    /// <summary>Counted before the password is checked, so that many at once can't all slip through. Accept takes a right one back.</summary>
    public void Begin(HttpContext context, string account)
    {
        if (!IsLimited(context))
            return;

        var address = RateLimitExtensions.GetClientIpPartition(context);
        lock (_counts)
        {
            var now = clock.GetUtcNow();
            if (_cleanAt <= now)
            {
                foreach (var key in _counts.Where(item => item.Value.Ends <= now).Select(item => item.Key).ToArray())
                    _counts.Remove(key);
                _cleanAt = now + TimeSpan.FromMinutes(1);
            }

            var allowed = PerAddress;
            if (Count((account, null)) >= Attack)
                allowed = PerAddressUnderAttack;
            if (Count((account, address)) >= allowed)
                throw new XRPCError(ResponseType.RateLimitExceeded, new ErrorDetail("RateLimitExceeded", "Too many attempts. Try again in a few minutes."));
            Add((account, null));
            Add((account, address));

            int Count((string, string?) key)
            {
                if (_counts.TryGetValue(key, out var item) && item.Ends > now)
                    return item.Count;
                return 0;
            }

            void Add((string, string?) key)
            {
                var ends = now + Window;
                if (Count(key) > 0)
                    ends = _counts[key].Ends;
                _counts[key] = (Count(key) + 1, ends);
            }
        }
    }

    public void Accept(HttpContext context, string account)
    {
        if (!IsLimited(context))
            return;
        lock (_counts)
        {
            foreach (var key in new[] { (account, (string?)null), (account, RateLimitExtensions.GetClientIpPartition(context)) })
            {
                if (_counts.TryGetValue(key, out var item) && item.Count > 0)
                    _counts[key] = item with { Count = item.Count - 1 };
            }
        }
    }

    /// <summary>Signs in with a password. An account's handle, email address and DID count as one, and an unknown name counts like a known one.</summary>
    public async Task<AccountRepository.LoginResult> LoginAsync(HttpContext context, AccountRepository accounts, string identifier, string password, bool allowTakendown = false)
    {
        if (identifier.Length > MaxIdentifier)
            throw new XRPCError(new AuthRequiredErrorDetail("Invalid username or password"));

        var name = identifier.ToLowerInvariant();
        ActorAccount? account;
        if (name.Contains('@'))
            account = await accounts.GetAccountByEmailAsync(name, new AvailabilityFlags(true, true));
        else
            account = await accounts.GetAccountAsync(name, new AvailabilityFlags(true, true));

        var key = account?.Did ?? name;
        Begin(context, key);
        var login = await accounts.LoginAsync(identifier, password, allowTakendown);
        Accept(context, key);
        return login;
    }

    private bool IsLimited(HttpContext context)
    {
        if (!environment.PDS_RATE_LIMITS_ENABLED || RateLimitExtensions.ShouldBypass(context, environment))
            return false;
        if (!RateLimitExtensions.CameThroughProxy(context))
            return true;

        if (Interlocked.Exchange(ref _warned, 1) == 0)
            logger.LogWarning("A request came with X-Forwarded-For from {Address}. Behind a reverse proxy, wrong passwords aren't limited per account, " +
                "and everyone behind it shares one rate limit.", context.Connection.RemoteIpAddress);
        return false;
    }
}
