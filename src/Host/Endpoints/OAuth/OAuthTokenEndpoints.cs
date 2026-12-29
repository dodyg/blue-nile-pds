using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Serialization;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Xrpc;
using Microsoft.IdentityModel.Tokens;

namespace BlueNilePds.Host.Endpoints.OAuth;

public static class OAuthTokenEndpoints
{
    private static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(15);

    public static WebApplication MapOAuthTokenEndpoints(this WebApplication app)
    {
        app.MapPost("oauth/token", TokenAsync).RequireRateLimiting("auth-sensitive");
        app.MapPost("oauth/revoke", RevokeAsync).RequireRateLimiting("auth-sensitive");
        return app;
    }

    /// <summary>Reads the form, answers errors the way OAuth clients expect, and hands out the current nonce.</summary>
    internal static async Task<IResult> HandleAsync(HttpContext context, string path, DpopVerifier dpop, Func<IFormCollection, Task<IResult>> handle)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["DPoP-Nonce"] = dpop.Nonce();
        try
        {
            if (!context.Request.HasFormContentType)
                throw new OAuthException("invalid_request", "Expected a form.");

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var entryway = context.RequestServices.GetRequiredService<EntrywayRelayService>();
            if (entryway.IsConfigured)
                return await entryway.ForwardFormAsync(context.Request, path, form, context.RequestAborted);
            if (form.Any(field => field.Value.Count > 1))
                throw new OAuthException("invalid_request", "A field was sent more than once.");
            return await handle(form);
        }
        catch (DpopException e)
        {
            return Results.Json(new { error = e.Error, error_description = e.Message }, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (OAuthException e)
        {
            return Results.Json(new { error = e.Error, error_description = e.Message }, statusCode: e.Status);
        }
    }

    private static Task<IResult> TokenAsync(HttpContext context, OAuthClients clients, OAuthStore store, SpacePermissionResolver permissions, DpopVerifier dpop,
        AccountRepository accounts, ActorRepositoryProvider actors, GroupSignIn groups, ServiceConfig service, SecretsConfig secrets, TimeProvider clock, CancellationToken ct) =>
        HandleAsync(context, "/oauth/token", dpop, async form =>
        {
            var grant = form["grant_type"].ToString();
            if (grant is not ("authorization_code" or "refresh_token"))
                throw new OAuthException("unsupported_grant_type", "Only the authorization_code and refresh_token grants are supported.");

            var key = dpop.Verify(context.Request.Headers["DPoP"], "POST", service.PublicUrl + "/oauth/token");
            var client = await clients.GetAsync(form["client_id"], ct);
            var clientKey = await clients.AuthenticateAsync(client, form, ct);
            if (grant == "authorization_code")
            {
                var (session, refresh, request) = await store.RedeemAsync(form["code"].ToString(), client, clientKey, key, form["code_verifier"].ToString(),
                    form["redirect_uri"].ToString(), ct);
                await RequireAccountAsync(session);
                try
                {
                    if (session.MemberDid is not null && !await groups.MayActAsync(session.MemberDid, ct))
                    {
                        await store.EndAsync(session.Id, ct);
                        throw InactiveMember();
                    }
                }
                catch (XRPCError)
                {
                    // It can't be checked now. The code works only once, and the session is checked again on every use.
                }
                return Answer(session, refresh, request.Space);
            }
            else
            {
                if (!client.MayRefresh)
                    throw new OAuthException("unauthorized_client", "The app didn't declare the refresh_token grant.");

                var session = await store.FindByRefreshAsync(form["refresh_token"].ToString(), client, clientKey, key, ct);
                await RequireAccountAsync(session);
                var current = session.Permissions.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (session.MemberDid is not null)
                    await RequireMemberAsync(session);
                else try
                {
                    var resolved = await permissions.ResolveAsync(session.Scope, ct);
                    current = [.. resolved.Grants, .. resolved.Others];
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // A permission set that can't be read now keeps what it held before.
                }

                var refresh = await store.RotateAsync(session, client, string.Join(' ', current), ct);
                return Answer(session, refresh, current.Where(SpacePermission.IsSpaceScope));
            }

            // What the group's member approved stays as it was. Their roles are looked at again on every use.
            async Task RequireMemberAsync(Token session)
            {
                await using var actor = actors.Open(session.Did);
                if (await actor.Spaces.GetGroupMemberAsync(session.MemberDid!, ct) is null)
                {
                    await store.EndAsync(session.Id, ct);
                    throw new OAuthException("invalid_grant", "The person who approved this session is no longer a member of the group.");
                }
                try
                {
                    if (!await groups.MayActAsync(session.MemberDid!, ct))
                        throw InactiveMember();
                }
                catch (XRPCError e)
                {
                    // Not invalid_grant, which would make the app drop a session that is still good.
                    throw new OAuthException("temporarily_unavailable", e.Message, StatusCodes.Status503ServiceUnavailable);
                }
            }

            static OAuthException InactiveMember() => new("invalid_grant", "The account of the person who approved this session isn't active.");

            async Task RequireAccountAsync(Token session)
            {
                if (await accounts.GetAccountAsync(session.Did, new AvailabilityFlags(true, true)) is { SoftDeleted: false })
                    return;
                await store.EndAsync(session.Id, ct);
                throw new OAuthException("invalid_grant", "The account isn't available.");
            }

            IResult Answer(Token session, string refresh, IEnumerable<string> spaces)
            {
                string? offered = null;
                if (client.MayRefresh)
                    offered = refresh;
                return Results.Ok(new TokenResponse
                {
                    AccessToken = CreateAccessToken(session, spaces, service, secrets, clock),
                    RefreshToken = offered,
                    ExpiresIn = (long)AccessLifetime.TotalSeconds,
                    Scope = session.Scope,
                    Sub = session.Did,
                    Member = session.MemberDid
                });
            }
        });

    private static Task<IResult> RevokeAsync(HttpContext context, OAuthClients clients, OAuthStore store, DpopVerifier dpop, SecretsConfig secrets, ServiceConfig service,
        CancellationToken ct) =>
        HandleAsync(context, "/oauth/revoke", dpop, async form =>
        {
            var client = await clients.GetAsync(form["client_id"], ct);
            await clients.AuthenticateAsync(client, form, ct);
            var token = form["token"].ToString();
            if (token.Length == 0)
                throw new OAuthException("invalid_request", "Expected a token.");

            await store.RevokeAsync(ReadSessionId(token, service, secrets), token, client.Id, ct);
            return Results.Ok(new { });
        });

    private static string CreateAccessToken(Token session, IEnumerable<string> spaces, ServiceConfig service, SecretsConfig secrets, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var claims = new List<Claim>
        {
            new("sub", session.Did),
            new("iss", service.PublicUrl),
            new("scope", session.Scope),
            new("aud", service.Did),
            new("iat", now.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new("jti", Guid.NewGuid().ToString()),
            new("sid", session.Id),
            new("client_id", session.ClientId),
            new("cnf", $$"""{"jkt":"{{session.DpopKey}}"}""", JsonClaimValueTypes.Json)
        };
        var grants = string.Join(' ', spaces);
        if (grants.Length > 0)
            claims.Add(new Claim("space_grants", grants));

        return new JwtSecurityTokenHandler().CreateEncodedJwt(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = (now + AccessLifetime).UtcDateTime,
            SigningCredentials = new SigningCredentials(Key(secrets), SecurityAlgorithms.HmacSha256),
            TokenType = "at+jwt"
        });
    }

    private static string? ReadSessionId(string token, ServiceConfig service, SecretsConfig secrets)
    {
        try
        {
            var principal = new JwtSecurityTokenHandler { MapInboundClaims = false }.ValidateToken(token, new TokenValidationParameters
            {
                ValidIssuer = service.PublicUrl,
                ValidAudience = service.Did,
                ValidateLifetime = false,
                IssuerSigningKey = Key(secrets),
                ValidTypes = ["at+jwt"]
            }, out _);
            return principal.FindFirst("sid")?.Value;
        }
        catch (Exception e) when (e is SecurityTokenException or ArgumentException)
        {
            return null;
        }
    }

    private static SymmetricSecurityKey Key(SecretsConfig secrets) => new(Encoding.UTF8.GetBytes(secrets.JwtSecret));
}

public record TokenResponse
{
    [JsonPropertyName("access_token")] public required string AccessToken { get; init; }
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; init; }
    [JsonPropertyName("token_type")] public string TokenType { get; init; } = "DPoP";
    [JsonPropertyName("expires_in")] public required long ExpiresIn { get; init; }
    [JsonPropertyName("scope")] public required string Scope { get; init; }
    [JsonPropertyName("sub")] public required string Sub { get; init; }
    /// <summary>In a session for a group, the member who approved it.</summary>
    [JsonPropertyName("member"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Member { get; init; }
}
