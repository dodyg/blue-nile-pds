using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Core.Identity;
using BlueNilePds.Host.Services.OAuth;
using Jose;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Middleware;

public record AuthVerifierConfig(
    string JwtKey,
    string AdminPass,
    string PublicUrl,
    string PdsDid,
    string? EntrywayUrl,
    string? EntrywayDid,
    string? EntrywayJwtVerifyKeyK256PublicKeyHex,
    string? EntrywayAdminToken,
    string? ModServiceDid);

public class AuthVerifier
{

    public enum AuthScope
    {
        Access,
        Refresh,
        AppPass,
        AppPassPrivileged,
        SignupQueued,
        Takendown
    }

    public static readonly IReadOnlyDictionary<AuthScope, string> ScopeMap = new Dictionary<AuthScope, string>
    {
        {AuthScope.Access, Auth.ACCESS_TOKEN_SCOPE},
        {AuthScope.Refresh, Auth.REFRESH_TOKEN_SCOPE},
        {AuthScope.AppPass, "com.atproto.appPass"},
        {AuthScope.AppPassPrivileged, "com.atproto.appPassPrivileged"},
        {AuthScope.SignupQueued, "com.atproto.signupQueued"},
        {AuthScope.Takendown, "com.atproto.takendown"}
    };

    private readonly AccountRepository _accountRepository;
    private readonly AuthVerifierConfig _config;
    private readonly IdResolver _idResolver;
    private readonly string? _entrywayJwtDidKey;
    private readonly ILogger<AuthVerifier> _logger;
    private readonly DpopVerifier _dpop;
    private readonly OAuthStore _oauth;

    public AuthVerifier(AccountRepository accountRepository, IdResolver idResolver, AuthVerifierConfig config, ILogger<AuthVerifier> logger, DpopVerifier dpop, OAuthStore oauth)
    {
        _dpop = dpop;
        _oauth = oauth;
        _accountRepository = accountRepository;
        _idResolver = idResolver;
        _config = config;
        _logger = logger;
        _entrywayJwtDidKey = string.IsNullOrWhiteSpace(config.EntrywayJwtVerifyKeyK256PublicKeyHex)
            ? null
            : Did.FormatDidKey(Const.SECP256K1_JWT_ALG, Convert.FromHexString(config.EntrywayJwtVerifyKeyK256PublicKeyHex));
    }

    public async Task<AccessOutput> AccessStandardAsync(HttpContext ctx, bool checkTakenDown = false, bool checkDeactivated = false, bool checkSuspended = false)
    {
        var auth = await ValidateAccessTokenAsync(ctx,
        [
            ScopeMap[AuthScope.Access],
            ScopeMap[AuthScope.AppPass],
            ScopeMap[AuthScope.AppPassPrivileged]
        ], checkTakenDown, checkDeactivated, checkSuspended);

        if (auth.AccessCredentials.Scope == ScopeMap[AuthScope.Takendown])
        {
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountTakenDown", "Account has been taken down"));
        }

        return auth;
    }

    public async Task<AccessOutput?> OptionalAccessStandardAsync(HttpContext ctx, bool checkTakenDown = false, bool checkDeactivated = false, bool checkSuspended = false)
    {
        var authorization = ctx.Request.Headers.Authorization;
        if (authorization.Count == 0 || string.IsNullOrWhiteSpace(authorization.ToString()))
        {
            return null;
        }

        return await AccessStandardAsync(ctx, checkTakenDown, checkDeactivated, checkSuspended);
    }

    public async Task<AccessOutput> AccessFullAsync(HttpContext ctx, bool checkTakenDown = false, bool checkDeactivated = false, bool checkSuspended = false)
    {
        var auth = await ValidateAccessTokenAsync(ctx,
        [
            ScopeMap[AuthScope.Access]
        ], checkTakenDown, checkDeactivated, checkSuspended);

        if (auth.AccessCredentials.Scope == ScopeMap[AuthScope.Takendown])
        {
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountTakenDown", "Account has been taken down"));
        }

        return auth;
    }

    public async Task<AccessOutput> AccessPrivilegedAsync(HttpContext ctx, bool checkTakenDown = false, bool checkDeactivated = false, bool checkSuspended = false)
    {
        var auth = await ValidateAccessTokenAsync(ctx,
        [
            ScopeMap[AuthScope.Access],
            ScopeMap[AuthScope.AppPassPrivileged]
        ], checkTakenDown, checkDeactivated, checkSuspended);

        if (auth.AccessCredentials.Scope == ScopeMap[AuthScope.Takendown])
        {
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountTakenDown", "Account has been taken down"));
        }

        return auth;
    }

    public RefreshOutput Refresh(HttpContext ctx)
    {
        var parsedHeader = ParseAuthorizationHeader(ctx.Request.Headers.Authorization);
        var result = ValidateBearerToken(parsedHeader, [
            ScopeMap[AuthScope.Refresh]
        ], new VerifyOptions
        {
            Audience = _config.PdsDid,
            Type = "rt+jwt"
        }, allowCnf: false);

        var decoded = JsonSerializer.Deserialize<Dictionary<string, object>>(result.Payload) ??
                      throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));

        if (!decoded.TryGetValue("jti", out var value) || string.IsNullOrWhiteSpace(value.ToString()))
        {
            throw new XRPCError(ResponseType.AuthRequired, new ErrorDetail("MissingTokenId", "Unexpected missing refresh token id"));
        }

        return new RefreshOutput(new RefreshCredentials
        {
            Did = result.Did,
            Scope = result.Scope,
            Audience = result.Audience,
            IsPrivileged = false,
            TokenId = value.ToString()!
        }, result.Token);
    }

    public async Task<AccessOutput> ValidateAccessTokenAsync(HttpContext ctx, string[] scopes, bool checkTakenDown = false, bool checkDeactivated = false, bool checkSuspended = false)
    {
        if (ctx.Response.HasStarted)
        {
            throw new InvalidOperationException("Response has already started");
        }

        ctx.Response.OnStarting(() =>
        {
            SetAuthHeaders(ctx);
            return Task.CompletedTask;
        });

        var (type, token) = ParseAuthorizationHeader(ctx.Request.Headers.Authorization);
        AccessOutput accessOutput;
        switch (type)
        {
            case AuthType.BEARER:
                accessOutput = ValidateBearerAccessToken(ctx, scopes);
                break;
            case AuthType.DPOP:
                accessOutput = await ValidateDpopAccessTokenAsync(ctx, scopes);
                break;
            default:
                throw new XRPCError(new InvalidTokenErrorDetail("Unexpected authorization type"));
        }

        if (checkTakenDown || checkDeactivated || checkSuspended)
        {
            await CheckAccountAsync(accessOutput.AccessCredentials.Did, checkTakenDown, checkDeactivated, checkSuspended);
        }

        return accessOutput;
    }

    /// <summary>Also for a write that waited its turn, during which the account may have been closed.</summary>
    public async Task CheckAccountAsync(string did, bool checkTakenDown = true, bool checkDeactivated = true, bool checkSuspended = true)
    {
        var found = await _accountRepository.GetAccountAsync(did, new AvailabilityFlags(checkTakenDown, checkDeactivated));
        if (found == null)
        {
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountNotFound", "Account not found"));
        }

        if (checkTakenDown && found.SoftDeleted)
        {
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountTakenDown", "Account has been taken down"));
        }

        if (checkDeactivated && found.DeactivatedAt != null)
        {
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountDeactivated", "Account has been deactivated"));
        }

        if (checkSuspended && found.SuspendedAt != null)
        {
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail("AccountSuspended", "Account has been suspended"));
        }
    }

    private AccessOutput ValidateBearerAccessToken(HttpContext ctx, string[] scopes)
    {
        var auth = ParseAuthorizationHeader(ctx.Request.Headers.Authorization);
        var validated = ValidateBearerToken(auth, scopes, new VerifyOptions
        {
            Audience = _config.PdsDid,
            Type = "at+jwt"
        }, allowCnf: false);

        return new AccessOutput(new AccessCredentials
        {
            Did = validated.Did,
            Scope = validated.Scope,
            Audience = validated.Audience,
            IsPrivileged = false
        }, validated.Token);
    }

    private async Task<AccessOutput> ValidateDpopAccessTokenAsync(HttpContext ctx, string[] scopes)
    {
        var auth = ParseAuthorizationHeader(ctx.Request.Headers.Authorization);
        ctx.Response.OnStarting(() =>
        {
            ctx.Response.Headers["DPoP-Nonce"] = _dpop.Nonce();
            return Task.CompletedTask;
        });
        if (IsOAuthToken(auth.Token))
        {
            return await ValidateOAuthAccessTokenAsync(ctx, auth.Token);
        }

        var legacyValidated = ValidateBearerToken(auth, scopes, new VerifyOptions
        {
            Audience = _config.PdsDid,
            Type = "at+jwt"
        }, allowCnf: true);

        try
        {
            var key = _dpop.VerifyUnbound(ctx.Request.Headers["DPoP"], ctx.Request.Method, _config.PublicUrl + ctx.Request.Path);
            using var claims = JsonDocument.Parse(legacyValidated.Payload);
            if (claims.RootElement.TryGetProperty("cnf", out var confirmation) && confirmation.GetProperty("jkt").GetString() != key)
            {
                throw new XRPCError(new InvalidTokenErrorDetail("DPoP proof key does not match token binding"));
            }
        }
        catch (DpopException e)
        {
            throw new XRPCError(new InvalidTokenErrorDetail(e.Message));
        }

        return new AccessOutput(new AccessCredentials
        {
            Did = legacyValidated.Did,
            Scope = legacyValidated.Scope,
            Audience = legacyValidated.Audience,
            IsPrivileged = false
        }, legacyValidated.Token);
    }

    private async Task<AccessOutput> ValidateOAuthAccessTokenAsync(HttpContext ctx, string token)
    {
        try
        {
            var validated = ValidateOAuthToken(token);
            using var claims = JsonDocument.Parse(validated.Payload);
            var root = claims.RootElement;
            var key = _dpop.Verify(ctx.Request.Headers["DPoP"], ctx.Request.Method, _config.PublicUrl + ctx.Request.Path, token);
            if (key != root.GetProperty("cnf").GetProperty("jkt").GetString())
            {
                throw new XRPCError(new InvalidTokenErrorDetail("DPoP proof key does not match token binding"));
            }

            var credentials = new AccessCredentials
            {
                Did = validated.Did,
                Scope = validated.Scope,
                IsOAuth = true,
                Permissions = new OAuthPermissions(validated.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries)),
                Audience = validated.Audience,
                IsPrivileged = false
            };

            // An entryway keeps its own sessions. Ours are looked up on every request, so that ending one works at once.
            if (root.GetProperty("iss").GetString() == _config.PublicUrl)
            {
                Token? session = null;
                if (root.TryGetProperty("sid", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    session = await _oauth.GetAsync(id.GetString()!, validated.Did, ctx.RequestAborted);
                }

                if (session is null)
                {
                    throw new XRPCError(new InvalidTokenErrorDetail("The session has ended"));
                }

                var grants = "";
                if (root.TryGetProperty("space_grants", out var space) && space.ValueKind == JsonValueKind.String)
                {
                    grants = space.GetString()!;
                }

                credentials = credentials with
                {
                    SpaceGrants = grants.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                    Permissions = new OAuthPermissions(session.Permissions.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                };

                if (session.MemberDid is not null)
                {
                    var actors = ctx.RequestServices.GetRequiredService<ActorRepositoryProvider>();
                    GroupMember? member = null;
                    if (actors.Exists(session.Did))
                    {
                        await using var actor = actors.Open(session.Did);
                        member = await actor.Spaces.GetGroupMemberAsync(session.MemberDid, ctx.RequestAborted);
                    }

                    if (member is null)
                    {
                        await _oauth.EndAsync(session.Id, ctx.RequestAborted);
                        throw new XRPCError(new InvalidTokenErrorDetail("The session has ended"));
                    }

                    // The session is kept, because their account may be active again later.
                    if (!await ctx.RequestServices.GetRequiredService<GroupSignIn>().MayActAsync(session.MemberDid, ctx.RequestAborted))
                    {
                        throw new XRPCError(new InvalidTokenErrorDetail("The account of the person who approved this session isn't active"));
                    }

                    credentials = credentials with { Member = member };
                }
            }

            OAuthAccess.Check(ctx, credentials);
            return new AccessOutput(credentials, validated.Token);
        }
        catch (DpopException e)
        {
            Challenge(ctx, e.Error, e.Message);
            throw new XRPCError(ResponseType.AuthRequired, new ErrorDetail(e.Error, e.Message));
        }
        catch (XRPCError e) when (e.Error == "InvalidToken")
        {
            Challenge(ctx, "invalid_token", e.Message);
            throw new XRPCError(ResponseType.AuthRequired, new ErrorDetail("InvalidToken", e.Message));
        }
    }

    // Set as the response starts, because the error handler clears the headers.
    private static void Challenge(HttpContext ctx, string error, string message)
    {
        ctx.Response.OnStarting(() =>
        {
            ctx.Response.Headers.WWWAuthenticate = $"DPoP algs=\"ES256\", error=\"{error}\", error_description=\"{message}\"";
            return Task.CompletedTask;
        });
    }

    private bool IsOAuthToken(string token)
    {
        var payload = DecodeJwtSection(token, 1);
        if (payload == null)
        {
            return false;
        }

        if (payload.TryGetValue("scope", out var scopeElement) &&
            scopeElement.ValueKind == JsonValueKind.String &&
            scopeElement.GetString()?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains("atproto", StringComparer.Ordinal) == true)
        {
            return true;
        }

        return payload.TryGetValue("iss", out var issElement) &&
               issElement.ValueKind == JsonValueKind.String &&
               string.Equals(issElement.GetString(), _config.EntrywayUrl, StringComparison.Ordinal);
    }

    private ValidatedBearer ValidateOAuthToken(string token)
    {
        var payload = VerifyOAuthJwt(token);
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payload)
                   ?? throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));

        if (!data.TryGetValue("sub", out var didElement) ||
            didElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(didElement.GetString()) ||
            !didElement.GetString()!.StartsWith("did:", StringComparison.Ordinal))
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed token"));
        }

        if (!data.TryGetValue("scope", out var scopeElement) ||
            scopeElement.ValueKind != JsonValueKind.String)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed token"));
        }

        var scope = scopeElement.GetString()!;
        var scopeTokens = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!scopeTokens.Contains("atproto", StringComparer.Ordinal))
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Bad token scope"));
        }

        if (!data.TryGetValue("aud", out var audienceElement) ||
            audienceElement.ValueKind != JsonValueKind.String ||
            audienceElement.GetString() != _config.PdsDid)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Invalid token audience"));
        }

        if (!data.TryGetValue("cnf", out var cnfElement) ||
            cnfElement.ValueKind != JsonValueKind.Object ||
            !cnfElement.TryGetProperty("jkt", out var jktElement) ||
            jktElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(jktElement.GetString()))
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed token"));
        }

        return new ValidatedBearer(didElement.GetString()!, scope, token, payload, audienceElement.GetString());
    }

    private string VerifyOAuthJwt(string token)
    {
        var payload = DecodeJwtSection(token, 1)
                      ?? throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));

        if (payload.TryGetValue("iss", out var issElement) &&
            issElement.ValueKind == JsonValueKind.String &&
            string.Equals(issElement.GetString(), _config.EntrywayUrl, StringComparison.Ordinal))
        {
            return VerifyEntrywayOAuthJwt(token);
        }

        return JwtVerify(token, new VerifyOptions
        {
            Audience = _config.PdsDid,
            Type = "at+jwt"
        }).payload;
    }

    private string VerifyEntrywayOAuthJwt(string token)
    {
        if (string.IsNullOrWhiteSpace(_config.EntrywayUrl) || string.IsNullOrWhiteSpace(_entrywayJwtDidKey))
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
        }

        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
        }

        try
        {
            var headerJson = Encoding.UTF8.GetString(Base64Url.Decode(parts[0]));
            var payloadJson = Encoding.UTF8.GetString(Base64Url.Decode(parts[1]));
            var header = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(headerJson)
                         ?? throw new Exception();
            var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payloadJson)
                          ?? throw new Exception();

            if (header.TryGetValue("typ", out var typElement) &&
                typElement.ValueKind == JsonValueKind.String &&
                typElement.GetString() != "at+jwt")
            {
                throw new XRPCError(new InvalidTokenErrorDetail("Invalid token type"));
            }

            if (!header.TryGetValue("alg", out var algElement) ||
                algElement.ValueKind != JsonValueKind.String ||
                algElement.GetString() != Const.SECP256K1_JWT_ALG)
            {
                throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
            }

            if (!payload.TryGetValue("iss", out var issElement) ||
                issElement.ValueKind != JsonValueKind.String ||
                !string.Equals(issElement.GetString(), _config.EntrywayUrl, StringComparison.Ordinal))
            {
                throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
            }

            if (!payload.TryGetValue("aud", out var audienceElement) ||
                audienceElement.ValueKind != JsonValueKind.String ||
                audienceElement.GetString() != _config.PdsDid)
            {
                throw new XRPCError(new InvalidTokenErrorDetail("Invalid token audience"));
            }

            if (!payload.TryGetValue("exp", out var expElement) ||
                expElement.ValueKind != JsonValueKind.Number ||
                !expElement.TryGetInt64(out var exp) ||
                exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
            }

            var signingInput = Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}");
            var sig = Base64Url.Decode(parts[2]);
            if (!Verify.VerifySignature(_entrywayJwtDidKey, signingInput, sig, null, algElement.GetString()))
            {
                throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
            }

            return payloadJson;
        }
        catch (XRPCError)
        {
            throw;
        }
        catch
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
        }
    }

    private Dictionary<string, JsonElement>? DecodeJwtSection(string token, int partIndex)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        try
        {
            var json = Encoding.UTF8.GetString(Base64Url.Decode(parts[partIndex]));
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to decode JWT section at index {PartIndex}", partIndex);
            return null;
        }
    }

    private ValidatedBearer ValidateBearerToken(ParsedAuthHeader auth, string[] scopes, VerifyOptions options, bool allowCnf = false)
    {
        if (auth.Type != AuthType.BEARER && auth.Type != AuthType.DPOP)
        {
            throw new XRPCError(new AuthRequiredErrorDetail("Invalid auth type"));
        }

        if (string.IsNullOrWhiteSpace(auth.Token))
        {
            throw new XRPCError(ResponseType.AuthRequired, new ErrorDetail("AuthMissing", "Missing token"));
        }

        var (payload, headers) = JwtVerify(auth.Token, options);

        if (headers["typ"].ToString() != options.Type)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Invalid token type"));
        }

        var data = JsonSerializer.Deserialize<Dictionary<string, object>>(payload) ?? throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
        var did = data["sub"].ToString();
        var scope = data["scope"].ToString();
        var audience = data.TryGetValue("aud", out var aud) ? aud.ToString() : null;
        if (string.IsNullOrWhiteSpace(did) || !did.StartsWith("did:"))
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed token"));
        }

        if (audience != null && !audience.StartsWith("did:"))
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed token"));
        }

        if (data.ContainsKey("cnf") && !allowCnf)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed token"));
        }

        if (string.IsNullOrWhiteSpace(scope) || !IsAuthScope(scope) || scopes.Length > 0 && !scopes.Contains(scope))
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Bad token scope"));
        }

        return new ValidatedBearer(did, scope, auth.Token, payload, audience);
    }

    private static bool IsAuthScope(string scope)
    {
        return ScopeMap.Values.Contains(scope);
    }

    private (string payload, IDictionary<string, object> protectedHeader) JwtVerify(string token, VerifyOptions options)
    {
        try
        {
            var json = JWT.Verify(token, Encoding.UTF8.GetBytes(_config.JwtKey));
            var headers = JWT.Headers(token);
            var type = headers["typ"]?.ToString();
            if (type != options.Type)
            {
                throw new XRPCError(new InvalidTokenErrorDetail("Invalid token type"));
            }

            var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
            if (payload != null && payload.TryGetValue("exp", out var expClaim))
            {
                var expTime = DateTimeOffset.FromUnixTimeSeconds(expClaim.GetInt64());
                if (expTime < DateTimeOffset.UtcNow)
                {
                    throw new XRPCError(new ExpiredTokenErrorDetail("Token has expired"));
                }
            }

            if (options.Audience != null)
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, object>>(json) ??
                           throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
                var aud = data["aud"].ToString();
                if (aud != options.Audience)
                {
                    throw new XRPCError(new InvalidTokenErrorDetail("Invalid token audience"));
                }
            }

            return (json, headers);
        }
        catch (Exception e)
        {
            _logger.LogWarning("JWT validation failed: {Error}", e.Message);
            throw new XRPCError(new InvalidTokenErrorDetail("Token could not be verified"));
        }
    }

    private ParsedAuthHeader ParseAuthorizationHeader(string? authorization)
    {
        if (authorization == null)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Missing authorization header"));
        }

        var result = authorization.Split(' ');
        if (result.Length != 2)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed authorization header"));
        }

        var authType = result[0].ToUpper();
        if (!Enum.TryParse<AuthType>(authType, out var type))
        {
            throw new XRPCError(new InvalidTokenErrorDetail($"Unsupported authorization type: {authType}"));
        }

        return new ParsedAuthHeader(type, result[1]);
    }
    private ParsedBasicAuth? ParseBasicAuthorization(string? authorization)
    {
        if (authorization == null)
        {
            return null;
        }

        var result = authorization.Split(' ');
        if (result.Length != 2)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed authorization header"));
        }

        var authType = result[0].ToUpper();
        if (authType != "BASIC")
        {
            throw new XRPCError(new InvalidTokenErrorDetail($"Unsupported authorization type: {authType}"));
        }

        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(result[1]));
        var parts = decoded.Split(':');
        if (parts.Length != 2)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed basic auth header"));
        }

        return new ParsedBasicAuth(parts[0], parts[1]);
    }

    private void SetAuthHeaders(HttpContext ctx)
    {
        var res = ctx.Response;
        res.Headers.CacheControl = "private";
        var currentVary = res.Headers.Vary;
        const string authorization = "Authorization";
        if (currentVary.Count == 0)
        {
            res.Headers.Vary = authorization;
        }
        else
        {
            var alreadyIncluded = currentVary.Contains(authorization);
            if (!alreadyIncluded)
            {
                res.Headers.Append("Vary", authorization);
            }
        }
    }
    public Task<AdminOutput> AdminTokenAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(header))
        {
            var parts = header.Split(' ', 2);
            if (parts.Length == 2 && parts[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(_config.EntrywayAdminToken) &&
                    parts[1] == _config.EntrywayAdminToken)
                {
                    return Task.FromResult(new AdminOutput(new AdminCredentials(), ""));
                }
            }
            else if (parts.Length == 2 && parts[0].Equals("Basic", StringComparison.OrdinalIgnoreCase))
            {
                var auth = ParseBasicAuthorization(header);
                if (auth != null && auth.Username == "admin" && auth.Password == _config.AdminPass)
                {
                    return Task.FromResult(new AdminOutput(new AdminCredentials(), ""));
                }
            }
        }

        throw new XRPCError(new AuthRequiredErrorDetail("Invalid admin credentials"));
    }

    public async Task<AccessOutput> ModeratorAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(header))
        {
            throw new XRPCError(new AuthRequiredErrorDetail("Missing authorization header"));
        }

        var parts = header.Split(' ', 2);
        if (parts.Length != 2)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Malformed authorization header"));
        }

        if (parts[0].Equals("Basic", StringComparison.OrdinalIgnoreCase))
        {
            await AdminTokenAsync(context);
            // Admin auth doesn't return AccessOutput, so construct one for moderator
            return new AccessOutput(new AccessCredentials
            {
                Did = "admin",
                Scope = "admin",
                Audience = _config.PdsDid,
                IsPrivileged = true
            }, "");
        }

        if (parts[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase))
        {
            return await ModServiceAsync(context, parts[1]);
        }

        throw new XRPCError(new InvalidTokenErrorDetail("Unexpected authorization type"));
    }

    public async Task<AccessOutput> ModServiceAsync(HttpContext context, string? token = null)
    {
        token ??= ParseAuthorizationHeader(context.Request.Headers.Authorization).Token;
        var payload = await ValidateServiceJwtAsync(token);
        var iss = payload.GetProperty("iss").GetString()!;

        if (!string.IsNullOrWhiteSpace(_config.ModServiceDid) && iss != _config.ModServiceDid)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Invalid mod service issuer"));
        }

        return new AccessOutput(new AccessCredentials
        {
            Did = iss,
            Scope = ScopeMap[AuthScope.Access],
            Audience = _config.PdsDid,
            IsPrivileged = false
        }, token);
    }

    public async Task<AccessOutput> UserServiceAuthAsync(HttpContext context)
    {
        var auth = ParseAuthorizationHeader(context.Request.Headers.Authorization);
        if (auth.Type != AuthType.BEARER)
        {
            throw new XRPCError(new AuthRequiredErrorDetail("Invalid auth type"));
        }

        var payload = await ValidateServiceJwtAsync(auth.Token);
        var iss = payload.GetProperty("iss").GetString()!;

        return new AccessOutput(new AccessCredentials
        {
            Did = iss,
            Scope = ScopeMap[AuthScope.Access],
            Audience = _config.PdsDid,
            IsPrivileged = false
        }, auth.Token);
    }

    public async Task<AccessOutput?> UserServiceAuthOptionalAsync(HttpContext context)
    {
        var auth = ParseAuthorizationHeader(context.Request.Headers.Authorization);
        if (auth.Type != AuthType.BEARER || string.IsNullOrWhiteSpace(auth.Token))
        {
            return null;
        }

        try
        {
            var payload = await ValidateServiceJwtAsync(auth.Token);
            var iss = payload.GetProperty("iss").GetString()!;
            return new AccessOutput(new AccessCredentials
            {
                Did = iss,
                Scope = ScopeMap[AuthScope.Access],
                Audience = _config.PdsDid,
                IsPrivileged = false
            }, auth.Token);
        }
        catch
        {
            return null;
        }
    }

    public async Task<AccessOutput> AuthorizationOrUserServiceAuthAsync(HttpContext context)
    {
        var auth = ParseAuthorizationHeader(context.Request.Headers.Authorization);
        if (auth.Type != AuthType.BEARER || string.IsNullOrWhiteSpace(auth.Token))
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Missing authorization header"));
        }

        var decoded = DecodeJwtSection(auth.Token, 1);
        if (decoded != null && decoded.TryGetValue("lxm", out _))
        {
            return await UserServiceAuthAsync(context);
        }

        return await AccessStandardAsync(context);
    }

    private async Task<JsonElement> ValidateServiceJwtAsync(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Invalid service JWT format"));
        }

        Dictionary<string, JsonElement> header;
        Dictionary<string, JsonElement> payload;
        try
        {
            var headerBytes = Base64Url.Decode(parts[0]);
            var payloadBytes = Base64Url.Decode(parts[1]);
            header = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(headerBytes) ?? throw new XRPCError(new InvalidTokenErrorDetail("Invalid token"));
            payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payloadBytes) ?? throw new XRPCError(new InvalidTokenErrorDetail("Invalid token"));
        }
        catch
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Invalid service JWT encoding"));
        }

        if (!header.TryGetValue("alg", out var algElement) || algElement.ValueKind != JsonValueKind.String)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Missing alg in service JWT"));
        }

        if (!payload.TryGetValue("iss", out var issElement) || issElement.ValueKind != JsonValueKind.String)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Missing iss in service JWT"));
        }

        if (!payload.TryGetValue("aud", out var audElement) || audElement.ValueKind != JsonValueKind.String || audElement.GetString() != _config.PdsDid)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Invalid audience in service JWT"));
        }

        if (!payload.TryGetValue("exp", out var expElement) || expElement.ValueKind != JsonValueKind.Number || !expElement.TryGetInt64(out var exp) || exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Service JWT has expired"));
        }

        var did = issElement.GetString()!;
        var didDoc = await _idResolver.DidResolver.EnsureResolveAsync(did);
        var signingKey = Atproto_Data.GetKey(didDoc);
        if (signingKey == null)
        {
            throw new XRPCError(new InvalidTokenErrorDetail("Could not resolve signing key for service JWT"));
        }

        var toSign = Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}");
        var sig = Base64Url.Decode(parts[2]);

        try
        {
            if (!Verify.VerifySignature(signingKey, toSign, sig, null, algElement.GetString()))
            {
                throw new XRPCError(new InvalidTokenErrorDetail("Invalid service JWT signature"));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Service JWT signature verification failed for {Did}", did);
            throw new XRPCError(new InvalidTokenErrorDetail("Invalid service JWT signature"));
        }

        return JsonSerializer.Deserialize<JsonElement>(Base64Url.Decode(parts[1]));
    }

    public abstract record AuthOutput
    {
        public AuthOutput(IAuthCredentials credentials, string artifacts)
        {
            Credentials = credentials;
            Artifacts = artifacts;
        }

        public IAuthCredentials Credentials { get; }
        public string Artifacts { get; }
    }

    public interface IAuthCredentials
    {
        public string Type { get; }
    }

    public record AccessOutput(AccessCredentials AccessCredentials, string Artifacts) : AuthOutput(AccessCredentials, Artifacts);
    public record RefreshOutput(RefreshCredentials RefreshCredentials, string Artifacts) : AuthOutput(RefreshCredentials, Artifacts);
    public record AdminOutput(AdminCredentials AdminCredentials, string Artifacts) : AuthOutput(AdminCredentials, Artifacts);

    public record AdminCredentials : IAuthCredentials
    {
        public string Type => "admin_token";
    }

    public record AccessCredentials : IAuthCredentials
    {
        public required string Did { get; init; }
        public required string Scope { get; init; }
        public required string? Audience { get; init; }
        public required bool IsPrivileged { get; init; }
        public string Type => "access";
        public bool IsOAuth { get; init; }
        public IReadOnlyList<string> SpaceGrants { get; init; } = [];
        /// <summary>What an OAuth session may do outside spaces. Null for other sessions, which aren't limited this way.</summary>
        public OAuthPermissions? Permissions { get; init; }
        /// <summary>In a session for a group, the member who approved it. Their roles limit it too.</summary>
        public GroupMember? Member { get; init; }
    }

    public record RefreshCredentials : IAuthCredentials
    {
        public required string Did { get; init; }
        public required string Scope { get; init; }
        public required string? Audience { get; init; }
        public required bool IsPrivileged { get; init; }
        public required string TokenId { get; init; }
        public string Type => "refresh";
    }

    public record ValidatedBearer(string Did, string Scope, string Token, string Payload, string? Audience);

    private record VerifyOptions
    {
        public string? Audience { get; init; }
        public string? Type { get; init; }
    }

    private enum AuthType
    {
        BASIC,
        BEARER,
        DPOP
    }

    private record ParsedAuthHeader(AuthType Type, string Token);

    private record ParsedBasicAuth(string Username, string Password);
}
