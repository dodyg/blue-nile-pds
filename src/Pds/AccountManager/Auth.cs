using System.Security.Cryptography;
using System.Text;
using BlueNilePds.Pds.AccountManager.Db;
using Jose;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RefreshToken = BlueNilePds.Pds.AccountManager.Db.RefreshToken;

namespace BlueNilePds.Pds.AccountManager;

public class Auth
{
    public const string ACCESS_TOKEN_SCOPE = "com.atproto.access";
    public const string REFRESH_TOKEN_SCOPE = "com.atproto.refresh";
    private readonly AccountManagerDb _accountDb;
    private readonly ILogger<Auth> _logger;

    public Auth(AccountManagerDb accountDb, ILogger<Auth> logger)
    {
        _accountDb = accountDb;
        _logger = logger;
    }

    public (string AccessToken, string RefreshToken) CreateTokens(string did,
        string jwtKey,
        string serviceDid,
        string? scope = null,
        string? jti = null,
        TimeSpan? expiresIn = null)
    {
        var accessToken = CreateAccessToken(did, jwtKey, serviceDid, scope, expiresIn);
        var refreshToken = CreateRefreshToken(did, jwtKey, serviceDid, jti, expiresIn);
        return (accessToken, refreshToken);
    }

    private byte[] GetKey(string jwtKey)
    {
        return Encoding.UTF8.GetBytes(jwtKey);
    }

    public string CreateAccessToken(string did, string jwtKey, string serviceDid, string? scope, TimeSpan? expiresIn)
    {
        var now = DateTimeOffset.UtcNow;

        var payload = new Dictionary<string, object>
        {
            ["scope"] = scope ?? ACCESS_TOKEN_SCOPE,
            ["sub"] = did,
            ["aud"] = serviceDid,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(expiresIn ?? TimeSpan.FromHours(2)).ToUnixTimeSeconds()
        };

        var headers = new Dictionary<string, object>
        {
            ["typ"] = "at+jwt"
        };

        var encoded = JWT.Encode(payload, GetKey(jwtKey), JwsAlgorithm.HS256, headers);
        return encoded;
    }

    /// <summary>
    ///     Unsafe for verification, should only be used w/ direct output from CreateRefreshToken
    /// </summary>
    public Types.RefreshToken DecodeRefreshTokenUnsafe(string token, string jwtKey)
    {
        var decoded = JWT.Decode<Dictionary<string, object>>(token, GetKey(jwtKey));
        if (decoded["scope"].ToString() != REFRESH_TOKEN_SCOPE)
        {
            throw new Exception("Invalid refresh token scope");
        }

        var sub = decoded["sub"].ToString() ?? throw new Exception("Missing sub");
        var exp = long.Parse(decoded["exp"].ToString() ?? throw new Exception("Missing exp"));
        var jti = decoded["jti"].ToString() ?? throw new Exception("Missing jti");
        return new Types.RefreshToken(sub, exp, jti);
    }

    public string CreateRefreshToken(string did, string jwtKey, string serviceDid, string? jti, TimeSpan? expiresIn)
    {
        var now = DateTimeOffset.UtcNow;
        jti ??= GetRefreshTokenId();

        var payload = new Dictionary<string, object>
        {
            ["scope"] = REFRESH_TOKEN_SCOPE,
            ["sub"] = did,
            ["aud"] = serviceDid,
            ["jti"] = jti,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(expiresIn ?? TimeSpan.FromDays(90)).ToUnixTimeSeconds()
        };

        var headers = new Dictionary<string, object>
        {
            ["typ"] = "rt+jwt"
        };

        var encoded = JWT.Encode(payload, GetKey(jwtKey), JwsAlgorithm.HS256, headers);
        return encoded;
    }

    public async Task<bool> StoreRefreshTokenAsync(Types.RefreshToken token, string? appPassword)
    {
        var match = await _accountDb.RefreshTokens.FirstOrDefaultAsync(t => t.Id == token.Jti);
        if (match != null)
        {
            return false;
        }

        var added = _accountDb.RefreshTokens.Add(new RefreshToken
        {
            Id = token.Jti,
            Did = token.Sub,
            AppPasswordName = appPassword,
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(token.Exp).UtcDateTime
        });

        try
        {
            await _accountDb.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            added.State = EntityState.Detached;
            if (await _accountDb.RefreshTokens.AnyAsync(t => t.Id == token.Jti))
            {
                return false;
            }
            throw;
        }
    }

    public async Task DeleteExpiredRefreshTokensAsync(string did, DateTimeOffset now)
    {
        var nowUtc = now.UtcDateTime;
        await _accountDb.RefreshTokens.Where(t => t.Did == did && t.ExpiresAt <= nowUtc).ExecuteDeleteAsync();
    }

    /// <summary>Returns false when the token is gone or already has another next id.</summary>
    public async Task<bool> AddRefreshGracePeriodAsync(string jti, DateTimeOffset expiresAt, string nextId)
    {
        var expires = expiresAt.UtcDateTime;
        return await _accountDb.RefreshTokens.Where(x => x.Id == jti && (x.NextId == null || x.NextId == nextId))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ExpiresAt, expires).SetProperty(x => x.NextId, nextId)) > 0;
    }

    public async Task<RefreshToken?> GetRefreshTokenAsync(string id)
    {
        return await _accountDb.RefreshTokens.FirstOrDefaultAsync(t => t.Id == id);
    }

    public async Task<(string AccessJwt, string RefreshJwt)?> RotateRefreshTokenAsync(string id, string jwtKey, string serviceDid)
    {
        // One transaction, so that a password change or a revocation either comes first or ends the new token too.
        await using var transaction = await _accountDb.Database.BeginTransactionAsync();
        var token = await _accountDb.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id);
        if (token == null) return null;

        // An app password allows less than the account's own, and nothing once it's revoked.
        var scope = ACCESS_TOKEN_SCOPE;
        if (token.AppPasswordName != null)
        {
            var appPassword = await _accountDb.AppPasswords.AsNoTracking().FirstOrDefaultAsync(p => p.Did == token.Did && p.Name == token.AppPasswordName);
            if (appPassword == null)
            {
                return null;
            }

            scope = AuthScopes.AppPass;
            if (appPassword.Privileged)
            {
                scope = AuthScopes.AppPassPrivileged;
            }
        }

        var now = DateTime.UtcNow;

        // take the chance to tidy all of a user's expired tokens
        await DeleteExpiredRefreshTokensAsync(token.Did, new DateTimeOffset(now));

        // Shorten the refresh token lifespan down from its
        // original expiration time to its revocation grace period.
        // SQLite forgets that the time is UTC, and it would be taken for local time below.
        var prevExpiresAt = DateTime.SpecifyKind(token.ExpiresAt, DateTimeKind.Utc);
        var refreshGrace = TimeSpan.FromHours(2);
        var graceExpiresAt = now.Add(refreshGrace);

        var expiresAt = graceExpiresAt < prevExpiresAt ? graceExpiresAt : prevExpiresAt;

        if (expiresAt <= now)
        {
            return null;
        }

        // Determine the next refresh token id: upon refresh token
        // reuse you always receive a refresh token with the same id.
        var nextId = token.NextId ?? GetRefreshTokenId();
        if (!await AddRefreshGracePeriodAsync(id, new DateTimeOffset(expiresAt), nextId))
        {
            // A concurrent refresh chose the next id first, or the token was revoked.
            nextId = await _accountDb.RefreshTokens.Where(t => t.Id == id).Select(t => t.NextId).FirstOrDefaultAsync();
            if (nextId == null)
            {
                return null;
            }
        }

        var tokens = CreateTokens(token.Did, jwtKey, serviceDid, scope, nextId);
        await StoreRefreshTokenAsync(DecodeRefreshTokenUnsafe(tokens.RefreshToken, jwtKey), token.AppPasswordName);
        await transaction.CommitAsync();
        return (tokens.AccessToken, tokens.RefreshToken);
    }

    public async Task<bool> RevokeRefreshTokenAsync(string jti)
    {
        _accountDb.RefreshTokens.RemoveRange(_accountDb.RefreshTokens.Where(t => t.Id == jti));
        return await _accountDb.SaveChangesAsync() > 0;
    }

    public async Task<bool> RevokeRefreshTokensByDidAsync(string did)
    {
        return await _accountDb.RefreshTokens.Where(t => t.Did == did).ExecuteDeleteAsync() > 0;
    }

    public async Task<bool> RevokeAppPasswordRefreshTokenAsync(string did, string appPassword)
    {
        _accountDb.RefreshTokens.RemoveRange(_accountDb.RefreshTokens.Where(t => t.Did == did && t.AppPasswordName == appPassword));
        return await _accountDb.SaveChangesAsync() > 0;
    }


    private static string GetRefreshTokenId()
    {
        using var rng = RandomNumberGenerator.Create();
        var bytes = new byte[32];
        rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes);
    }
}