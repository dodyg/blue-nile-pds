using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Pds.AccountManager.Db;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Host.Services.OAuth;

/// <summary>What an app asked for, kept while the person decides. Space and Others are the scope's permissions with its sets read.</summary>
public sealed record OAuthRequest(string RedirectUri, string Scope, string State, string CodeChallenge, string ResponseMode, string? LoginHint, string? Prompt,
    string[] Space, string[] Others, string[] Sets);

/// <summary>Requests, codes and sessions. Secrets are stored as hashes.</summary>
public sealed class OAuthStore(AccountManagerDb db, TimeProvider clock)
{
    public const string RequestPrefix = "urn:ietf:params:oauth:request_uri:";
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DecisionLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PublicLifetime = TimeSpan.FromDays(14);
    private static readonly TimeSpan ConfidentialLifetime = TimeSpan.FromDays(90);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<string> PushAsync(OAuthClient client, string? clientKey, string dpopKey, OAuthRequest request, CancellationToken ct)
    {
        await CleanAsync(ct);
        var id = NewSecret();
        db.AuthorizationRequests.Add(new AuthorizationRequest
        {
            Id = Hash(id),
            ClientId = client.Id,
            ClientKey = clientKey,
            DpopKey = dpopKey,
            Parameters = JsonSerializer.Serialize(request),
            ExpiresAt = Now + RequestLifetime
        });
        await db.SaveChangesAsync(ct);
        return RequestPrefix + id;
    }

    /// <summary>Opening the page gives the person longer to decide than the app had to send them there.</summary>
    public async Task<(string Id, OAuthRequest Request)?> FindAsync(string? requestUri, string? clientId, CancellationToken ct)
    {
        if (requestUri is null || clientId is null || !requestUri.StartsWith(RequestPrefix, StringComparison.Ordinal))
            return null;

        var id = Hash(requestUri[RequestPrefix.Length..]);
        var now = Now;
        var row = await db.AuthorizationRequests.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id && item.ClientId == clientId && item.CodeHash == null && item.ExpiresAt > now, ct);
        if (row is null)
            return null;

        return (id, JsonSerializer.Deserialize<OAuthRequest>(row.Parameters)!);
    }

    public Task ExtendAsync(string id, CancellationToken ct)
    {
        var expires = Now + DecisionLifetime;
        return db.AuthorizationRequests.Where(item => item.Id == id && item.Did == null).ExecuteUpdateAsync(set => set
            .SetProperty(item => item.ExpiresAt, expires).SetProperty(item => item.Did, ""), ct);
    }

    /// <summary>
    /// Remembers who signed in to decide for a group. Only the page that gets the returned ticket can go on with it. The hash is the password they
    /// signed in with here, and null when they signed in at their own server.
    /// </summary>
    public async Task<string?> SetMemberAsync(string id, string memberDid, string? passwordHash, CancellationToken ct)
    {
        var ticket = NewSecret();
        var hash = Hash(ticket);
        var now = Now;
        var changed = await db.AuthorizationRequests.Where(item => item.Id == id && item.CodeHash == null && item.ExpiresAt > now &&
                (passwordHash == null || db.Accounts.Any(account => account.Did == memberDid && account.PasswordSCrypt == passwordHash)))
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.MemberDid, memberDid).SetProperty(item => item.MemberTicket, hash), ct);
        if (changed != 1)
            return null;
        return ticket;
    }

    public async Task<string?> FindMemberAsync(string id, string ticket, CancellationToken ct)
    {
        var hash = Hash(ticket);
        return await db.AuthorizationRequests.AsNoTracking().Where(item => item.Id == id && item.MemberTicket == hash).Select(item => item.MemberDid).FirstOrDefaultAsync(ct);
    }

    public async Task<string?> ApproveAsync(string id, string did, string? memberDid, OAuthRequest request, string? passwordHash, CancellationToken ct)
    {
        var parameters = JsonSerializer.Serialize(request);
        var code = "cod-" + NewSecret();
        var hash = Hash(code);
        var now = Now;
        var expires = now + CodeLifetime;
        var changed = await db.AuthorizationRequests.Where(item => item.Id == id && item.CodeHash == null && item.ExpiresAt > now &&
                (passwordHash == null || db.Accounts.Any(account => account.Did == did && account.PasswordSCrypt == passwordHash))).ExecuteUpdateAsync(set => set
            .SetProperty(item => item.Did, did).SetProperty(item => item.MemberDid, memberDid).SetProperty(item => item.Parameters, parameters)
            .SetProperty(item => item.CodeHash, hash).SetProperty(item => item.CodeExpiresAt, expires), ct);
        if (changed != 1)
            return null;
        return code;
    }

    public Task DeclineAsync(string id, CancellationToken ct) => db.AuthorizationRequests.Where(item => item.Id == id && item.CodeHash == null).ExecuteDeleteAsync(ct);

    /// <summary>Exchanges a code once. A code that comes back a second time ends the session it started.</summary>
    public async Task<(Token Session, string RefreshToken, OAuthRequest Request)> RedeemAsync(string code, OAuthClient client, string? clientKey, string dpopKey,
        string verifier, string redirectUri, CancellationToken ct)
    {
        var hash = Hash(code);
        var now = Now;
        var row = await db.AuthorizationRequests.AsNoTracking().FirstOrDefaultAsync(item => item.CodeHash == hash && item.ClientId == client.Id, ct) ?? throw InvalidCode();
        if (row.TokenId is not null)
        {
            await EndAsync(row.TokenId, ct);
            throw InvalidCode();
        }

        var request = JsonSerializer.Deserialize<OAuthRequest>(row.Parameters)!;
        if (row.ClientKey != clientKey || row.DpopKey != dpopKey || request.RedirectUri != redirectUri || request.CodeChallenge != DpopVerifier.Hash(verifier))
            throw InvalidCode();

        var id = Guid.NewGuid().ToString("N");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var claimed = await db.AuthorizationRequests.Where(item => item.Id == row.Id && item.TokenId == null && item.CodeExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.TokenId, id), ct);
        if (claimed != 1)
            throw InvalidCode();

        var refresh = "ref-" + NewSecret();
        var session = new Token
        {
            Id = id,
            Did = row.Did!,
            MemberDid = row.MemberDid,
            ClientId = client.Id,
            ClientKey = clientKey,
            DpopKey = dpopKey,
            Scope = request.Scope,
            Permissions = string.Join(' ', request.Space.Concat(request.Others)),
            TokenHash = Hash(refresh),
            CreatedAt = now,
            ExpiresAt = now + Lifetime(client)
        };
        db.Tokens.Add(session);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (session, refresh, request);
    }

    /// <summary>The session a refresh token belongs to. One that was already exchanged was copied, so its session ends.</summary>
    public async Task<Token> FindByRefreshAsync(string refreshToken, OAuthClient client, string? clientKey, string dpopKey, CancellationToken ct)
    {
        var hash = Hash(refreshToken);
        var now = Now;
        var session = await db.Tokens.AsNoTracking().FirstOrDefaultAsync(item => item.TokenHash == hash && item.ExpiresAt > now, ct);
        if (session is null)
        {
            var used = await db.UsedRefreshTokens.AsNoTracking().FirstOrDefaultAsync(item => item.Id == hash, ct);
            if (used is not null)
                await EndAsync(used.TokenId, ct);
            throw InvalidRefresh();
        }

        if (session.ClientId != client.Id || session.DpopKey != dpopKey)
            throw InvalidRefresh();
        if (session.ClientKey != clientKey)
        {
            await EndAsync(session.Id, ct);
            throw InvalidRefresh();
        }

        return session;
    }

    public async Task<string> RotateAsync(Token session, OAuthClient client, string permissions, CancellationToken ct)
    {
        var refresh = "ref-" + NewSecret();
        var next = Hash(refresh);
        var now = Now;
        var expires = session.ExpiresAt;
        if (client.IsConfidential)
            expires = now + Lifetime(client);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.Tokens.Where(item => item.Id == session.Id && item.TokenHash == session.TokenHash).ExecuteUpdateAsync(set => set
            .SetProperty(item => item.TokenHash, next).SetProperty(item => item.ExpiresAt, expires).SetProperty(item => item.Permissions, permissions), ct);
        if (changed != 1)
        {
            await transaction.RollbackAsync(ct);
            await EndAsync(session.Id, ct);
            throw InvalidRefresh();
        }

        db.UsedRefreshTokens.Add(new UsedRefreshToken { Id = session.TokenHash, Did = session.Did, TokenId = session.Id, UsedAt = now });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return refresh;
    }

    public Task<Token?> GetAsync(string id, string did, CancellationToken ct)
    {
        var now = Now;
        return db.Tokens.AsNoTracking().FirstOrDefaultAsync(item => item.Id == id && item.Did == did && item.ExpiresAt > now, ct);
    }

    public async Task RevokeAsync(string? sessionId, string token, string clientId, CancellationToken ct)
    {
        var hash = Hash(token);
        var session = await db.Tokens.AsNoTracking().FirstOrDefaultAsync(item => (item.TokenHash == hash || item.Id == sessionId) && item.ClientId == clientId, ct);
        if (session is not null)
            await EndAsync(session.Id, ct);
    }

    public async Task EndMemberAsync(string did, string memberDid, CancellationToken ct)
    {
        await db.UsedRefreshTokens.Where(item => db.Tokens.Any(session => session.Id == item.TokenId && session.Did == did && session.MemberDid == memberDid)).ExecuteDeleteAsync(ct);
        await db.AuthorizationRequests.Where(item => item.Did == did && item.MemberDid == memberDid).ExecuteDeleteAsync(ct);
        await db.Tokens.Where(item => item.Did == did && item.MemberDid == memberDid).ExecuteDeleteAsync(ct);
    }

    public async Task EndAsync(string id, CancellationToken ct)
    {
        await db.Tokens.Where(item => item.Id == id).ExecuteDeleteAsync(ct);
        await db.UsedRefreshTokens.Where(item => item.TokenId == id).ExecuteDeleteAsync(ct);
    }

    // A day longer than they last, so that a code used twice is still recognised.
    private async Task CleanAsync(CancellationToken ct)
    {
        var now = Now;
        var old = now.AddDays(-1);
        await db.AuthorizationRequests.Where(item => item.ExpiresAt < old).ExecuteDeleteAsync(ct);
        await db.Tokens.Where(item => item.ExpiresAt < now).ExecuteDeleteAsync(ct);
        await db.UsedRefreshTokens.Where(item => !db.Tokens.Any(session => session.Id == item.TokenId)).ExecuteDeleteAsync(ct);
    }

    private static TimeSpan Lifetime(OAuthClient client)
    {
        if (client.IsConfidential)
            return ConfidentialLifetime;
        return PublicLifetime;
    }

    private static string NewSecret() => Jose.Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static OAuthException InvalidCode() => new("invalid_grant", "The authorization code is invalid, expired or already used.");
    private static OAuthException InvalidRefresh() => new("invalid_grant", "The refresh token is invalid, expired or already used.");
}
