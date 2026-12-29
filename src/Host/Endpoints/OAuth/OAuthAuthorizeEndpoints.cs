using System.Text.Json;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services;
using BlueNilePds.Host.Services.OAuth;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Xrpc;
using Microsoft.AspNetCore.WebUtilities;

namespace BlueNilePds.Host.Endpoints.OAuth;

/// <summary>Asking for a session (https://atproto.com/specs/oauth): the app pushes its request, then sends the person here to sign in and decide.</summary>
public static class OAuthAuthorizeEndpoints
{
    private const string Challenges = "oauth-code-challenge";
    private const string BrowserCookie = "__Host-oauth-sign-in";

    public static WebApplication MapOAuthAuthorizeEndpoints(this WebApplication app)
    {
        app.MapPost("oauth/par", PushAsync).RequireRateLimiting("auth-sensitive");
        app.MapGet("oauth/authorize", AuthorizeAsync);
        app.MapPost("oauth/authorize/consent", DecideAsync).RequireRateLimiting("auth-sensitive");
        app.MapPost("oauth/authorize/member", SignInMemberAsync).RequireRateLimiting("auth-sensitive");
        app.MapGet(PersonalSignIn.CallbackPath, FinishMemberAsync).RequireRateLimiting("auth-sensitive");
        app.MapGet(PersonalSignIn.MetadataPath, (PersonalSignIn people, ServerEnvironment environment) => Results.Json(people.Metadata(environment.PDS_SERVICE_NAME)));
        return app;
    }

    private static Task<IResult> PushAsync(HttpContext context, OAuthClients clients, OAuthStore store, SpacePermissionResolver permissions, DpopVerifier dpop,
        AccountManagerDb db, ServerEnvironment environment, ServiceConfig service, TimeProvider clock, CancellationToken ct) =>
        OAuthTokenEndpoints.HandleAsync(context, "/oauth/par", dpop, async form =>
        {
            var key = dpop.Verify(context.Request.Headers["DPoP"], "POST", service.PublicUrl + "/oauth/par");
            if (form.ContainsKey("request_uri") || form.ContainsKey("request"))
                throw Invalid("Expected the request's own fields.");
            if (form["dpop_jkt"].ToString() is { Length: > 0 } wanted && wanted != key)
                throw Invalid("The DPoP proof is signed with another key than dpop_jkt names.");

            var client = await clients.GetAsync(form["client_id"], ct);
            var clientKey = await clients.AuthenticateAsync(client, form, ct);
            var redirect = form["redirect_uri"].ToString();
            if (!client.AllowsRedirect(redirect) || environment.PDS_OAUTH_ALLOWED_REDIRECT_URIS.Count > 0 &&
                !environment.PDS_OAUTH_ALLOWED_REDIRECT_URIS.Contains(redirect, StringComparer.Ordinal))
                throw Invalid("The redirect_uri isn't one the app declared.");
            if (form["response_type"] != "code")
                throw new OAuthException("unsupported_response_type", "Only the code response type is supported.");

            var mode = form["response_mode"].ToString();
            if (mode.Length == 0)
                mode = "query";
            if (mode is not ("query" or "fragment"))
                throw Invalid("Only the query and fragment response modes are supported.");

            var state = form["state"].ToString();
            var challenge = form["code_challenge"].ToString();
            if (state.Length is 0 or > 2048)
                throw Invalid("Expected a state.");
            if (form["code_challenge_method"] != "S256" || challenge.Length != 43 || !challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw Invalid("Expected an S256 code_challenge.");

            var scopes = form["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
            if (!scopes.Contains("atproto") || !scopes.All(client.Scopes.Contains))
                throw new OAuthException("invalid_scope", "Expected the atproto scope, and only scopes the app declared.");

            var scope = string.Join(' ', scopes);
            ResolvedSpacePermissions resolved;
            try
            {
                resolved = await permissions.ResolveAsync(scope, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is not OutOfMemoryException)
            {
                throw new OAuthException("invalid_scope", "A requested permission is invalid or can't be read.");
            }

            if (!await SpaceAssertionReplay.TryConsumeAsync(db, Challenges, challenge, clock.GetUtcNow().AddDays(1).ToUnixTimeSeconds(), clock, ct))
                throw Invalid("The code_challenge was already used.");

            var request = new OAuthRequest(redirect, scope, state, challenge, mode, Text(form["login_hint"]), Text(form["prompt"]), resolved.Grants, resolved.Others,
                resolved.Sets.Select(set => JsonSerializer.Serialize(set)).ToArray());
            var uri = await store.PushAsync(client, clientKey, key, request, ct);
            return Results.Json(new { request_uri = uri, expires_in = (int)OAuthStore.RequestLifetime.TotalSeconds }, statusCode: StatusCodes.Status201Created);
        });

    private static async Task<IResult> AuthorizeAsync(HttpContext context, OAuthClients clients, OAuthStore store, AccountRepository accounts, ServerEnvironment environment,
        ServiceConfig service, EntrywayRelayService entryway, GroupSignIn groups, CancellationToken ct, string? client_id, string? request_uri)
    {
        if (entryway.IsConfigured)
            return Results.Redirect(entryway.BuildAbsoluteUrl($"/oauth/authorize{context.Request.QueryString}"));

        if (await store.FindAsync(request_uri, client_id, ct) is not { } found)
            return OAuthPages.Problem(context, environment, "This sign-in request has expired or was already used. Go back to the app and start again.");
        if (found.Request.Prompt == "none")
        {
            await store.DeclineAsync(found.Id, ct);
            return Return(context, service, found.Request, "error", "login_required");
        }

        await store.ExtendAsync(found.Id, ct);
        if (await FindGroupAsync(accounts, groups, found.Request, ct) is { } group)
            return await ShowMemberAsync(context, clients, environment, client_id!, request_uri!, found.Request, group, null, null, ct);
        return await ShowAsync(context, clients, accounts, environment, client_id!, request_uri!, found.Request, null, null, ct);
    }

    private static async Task<IResult> DecideAsync(HttpContext context, OAuthClients clients, OAuthStore store, AccountRepository accounts, ServerEnvironment environment,
        ServiceConfig service, EntrywayRelayService entryway, GroupSignIn groups, PasswordAttempts attempts, CancellationToken ct)
    {
        if (entryway.IsConfigured)
            return Results.NotFound();
        if (!context.Request.HasFormContentType)
            return OAuthPages.Problem(context, environment, "This sign-in request can't be read. Go back to the app and start again.");

        var form = await context.Request.ReadFormAsync(ct);
        var clientId = form["client_id"].ToString();
        var requestUri = form["request_uri"].ToString();
        if (await store.FindAsync(requestUri, clientId, ct) is not { } found)
            return OAuthPages.Problem(context, environment, "This sign-in request has expired or was already used. Go back to the app and start again.");

        if (form["decision"] != "approve")
        {
            await store.DeclineAsync(found.Id, ct);
            return Return(context, service, found.Request, "error", "access_denied");
        }

        if (form["ticket"].ToString() is { Length: > 0 } ticket)
        {
            try
            {
                // Their roles may have changed since the page was shown, so what they may give is worked out again.
                if (await store.FindMemberAsync(found.Id, ticket, ct) is not { } person || await FindGroupAsync(accounts, groups, found.Request, ct) is not { } group ||
                    await groups.OfferAsync(group.Did, person, found.Request, ct) is not { } offer ||
                    await store.ApproveAsync(found.Id, group.Did, offer.Member, offer.Request, null, ct) is not { } approved)
                    return OAuthPages.Problem(context, environment, "This sign-in request has expired or was already used. Go back to the app and start again.");
                return Return(context, service, found.Request, "code", approved);
            }
            catch (XRPCError e)
            {
                return OAuthPages.Problem(context, environment, e.Message);
            }
        }

        var identifier = Identifier(form);
        string? problem = null;
        string? did = null;
        string? passwordHash = null;
        try
        {
            var login = await attempts.LoginAsync(context, accounts, identifier, form["password"].ToString());
            did = login.Account.Did;
            passwordHash = login.PasswordHash;
            if (login.AppPasswordName is not null)
                problem = "Use your account password here, not an app password.";
            else if (await FindHintAsync(accounts, found.Request) is { } expected && expected.Did != did)
                problem = $"The app asked for @{expected.Handle}. Sign in with that account.";
            // Not looked up, because the answer would tell whether that address has an account.
            else if (IsEmail(found.Request.LoginHint) && !string.Equals(found.Request.LoginHint!.Trim(), login.Account.Email, StringComparison.OrdinalIgnoreCase))
                problem = "The app asked for another account. Sign in with that one.";
        }
        catch (XRPCError e)
        {
            problem = e.Message;
        }

        if (problem is not null || did is null)
            return await ShowAsync(context, clients, accounts, environment, clientId, requestUri, found.Request, identifier, problem, ct);

        if (await store.ApproveAsync(found.Id, did, null, found.Request, passwordHash, ct) is not { } code)
            return OAuthPages.Problem(context, environment, "This sign-in request has expired or was already used. Go back to the app and start again.");
        return Return(context, service, found.Request, "code", code);
    }

    /// <summary>For a group, whoever decides first shows who they are: here, or at their own server.</summary>
    private static async Task<IResult> SignInMemberAsync(HttpContext context, OAuthClients clients, OAuthStore store, AccountRepository accounts, ServerEnvironment environment,
        EntrywayRelayService entryway, GroupSignIn groups, PersonalSignIn people, PasswordAttempts attempts, CancellationToken ct)
    {
        if (entryway.IsConfigured)
            return Results.NotFound();
        if (!context.Request.HasFormContentType)
            return OAuthPages.Problem(context, environment, "This sign-in request can't be read. Go back to the app and start again.");

        var form = await context.Request.ReadFormAsync(ct);
        var clientId = form["client_id"].ToString();
        var requestUri = form["request_uri"].ToString();
        if (await store.FindAsync(requestUri, clientId, ct) is not { } found || await FindGroupAsync(accounts, groups, found.Request, ct) is not { } group)
            return OAuthPages.Problem(context, environment, "This sign-in request has expired or was already used. Go back to the app and start again.");

        var identifier = Identifier(form);
        var password = form["password"].ToString();
        if (identifier.Length == 0)
            return await ShowMemberAsync(context, clients, environment, clientId, requestUri, found.Request, group, null, "Enter your handle.", ct);

        // An unknown address is asked for a password too, so that this page doesn't tell which ones have an account.
        var local = identifier.Contains('@') || await groups.FindLocalAsync(identifier, ct) is not null;
        if (local && password.Length == 0)
            return await ShowMemberAsync(context, clients, environment, clientId, requestUri, found.Request, group, identifier, null, ct);

        if (!local)
        {
            try
            {
                var (location, browser) = await people.StartAsync(identifier, requestUri, clientId, ct);
                context.Response.Cookies.Append(BrowserCookie, browser, new CookieOptions
                {
                    HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromMinutes(10)
                });
                return OAuthPages.Elsewhere(context, environment, identifier, location);
            }
            catch (PersonalSignInException e)
            {
                return await ShowMemberAsync(context, clients, environment, clientId, requestUri, found.Request, group, null, e.Message, ct);
            }
        }

        string problem;
        try
        {
            var login = await attempts.LoginAsync(context, accounts, identifier, password);
            if (login.AppPasswordName is not null)
                problem = "Use your account password here, not an app password.";
            else if (await groups.FindLocalAsync(login.Account.Did, ct) is null)
                problem = "Your account is on another server. Enter your handle to sign in there.";
            else if (login.Account.SuspendedAt is not null)
                problem = "Account has been suspended";
            else if (login.Account.DeactivatedAt is not null)
                problem = "Account is deactivated.";
            else
                return await OfferAsync(context, clients, store, environment, groups, clientId, requestUri, found, group, login.Account.Did, login.PasswordHash, ct);
        }
        catch (XRPCError e)
        {
            problem = e.Message;
        }
        return await ShowMemberAsync(context, clients, environment, clientId, requestUri, found.Request, group, identifier, problem, ct);
    }

    private static async Task<IResult> FinishMemberAsync(HttpContext context, OAuthClients clients, OAuthStore store, AccountRepository accounts, ServerEnvironment environment,
        GroupSignIn groups, PersonalSignIn people, CancellationToken ct)
    {
        var pending = people.Take(context.Request.Query, context.Request.Cookies[BrowserCookie]);
        context.Response.Cookies.Delete(BrowserCookie, new CookieOptions { Secure = true, Path = "/" });
        if (pending is null || await store.FindAsync(pending.RequestUri, pending.ClientId, ct) is not { } found ||
            await FindGroupAsync(accounts, groups, found.Request, ct) is not { } group)
            return OAuthPages.Problem(context, environment, "This sign-in has expired or was started in another browser. Go back to the app and start again.");

        var problem = "The sign-in was cancelled.";
        try
        {
            if (await people.FinishAsync(pending, context.Request.Query, ct) is { } did)
                return await OfferAsync(context, clients, store, environment, groups, pending.ClientId, pending.RequestUri, found, group, did, null, ct);
        }
        catch (Exception e) when (e is PersonalSignInException or XRPCError)
        {
            problem = e.Message;
        }
        return await ShowMemberAsync(context, clients, environment, pending.ClientId, pending.RequestUri, found.Request, group, null, problem, ct);
    }

    private static async Task<IResult> OfferAsync(HttpContext context, OAuthClients clients, OAuthStore store, ServerEnvironment environment, GroupSignIn groups, string clientId,
        string requestUri, (string Id, OAuthRequest Request) found, ActorAccount group, string person, string? passwordHash, CancellationToken ct)
    {
        if (await groups.OfferAsync(group.Did, person, found.Request, ct) is not { } offer)
            return await ShowMemberAsync(context, clients, environment, clientId, requestUri, found.Request, group, null, $"You aren't a member of @{group.Handle}.", ct);
        if (offer.Request.Space.Sum(scope => scope.Length + 1) > 8192)
            return OAuthPages.Problem(context, environment, "The app asks for more than one session can hold. Try again with an app that asks for less.");
        if (await store.SetMemberAsync(found.Id, person, passwordHash, ct) is not { } ticket)
            return OAuthPages.Problem(context, environment, "This sign-in request has expired or was already used. Go back to the app and start again.");

        try
        {
            var client = await clients.GetAsync(clientId, ct);
            return OAuthPages.GroupConsent(context, environment, client, clients.IsTrusted(client), requestUri, offer, group.Handle ?? group.Did, ticket);
        }
        catch (OAuthException e)
        {
            return OAuthPages.Problem(context, environment, e.Message);
        }
    }

    private static async Task<IResult> ShowMemberAsync(HttpContext context, OAuthClients clients, ServerEnvironment environment, string clientId, string requestUri, OAuthRequest request,
        ActorAccount group, string? identifier, string? problem, CancellationToken ct)
    {
        try
        {
            var client = await clients.GetAsync(clientId, ct);
            return OAuthPages.Member(context, environment, client, clients.IsTrusted(client), requestUri, request, group.Handle ?? group.Did, identifier, problem);
        }
        catch (OAuthException e)
        {
            return OAuthPages.Problem(context, environment, e.Message);
        }
    }

    private static async Task<ActorAccount?> FindGroupAsync(AccountRepository accounts, GroupSignIn groups, OAuthRequest request, CancellationToken ct)
    {
        if (await FindHintAsync(accounts, request) is { SoftDeleted: false } account && await groups.IsGroupAsync(account.Did, ct))
            return account;
        return null;
    }

    private static string Identifier(IFormCollection form) => form["identifier"].ToString().Trim().TrimStart('@');

    private static async Task<IResult> ShowAsync(HttpContext context, OAuthClients clients, AccountRepository accounts, ServerEnvironment environment, string clientId,
        string requestUri, OAuthRequest request, string? identifier, string? problem, CancellationToken ct)
    {
        OAuthClient client;
        try
        {
            client = await clients.GetAsync(clientId, ct);
        }
        catch (OAuthException e)
        {
            return OAuthPages.Problem(context, environment, e.Message);
        }

        var account = await FindHintAsync(accounts, request);
        return OAuthPages.Consent(context, environment, client, clients.IsTrusted(client), requestUri, request, account?.Handle, identifier ?? request.LoginHint, problem);
    }

    private static bool IsEmail(string? hint) => hint?.Contains('@') == true && !hint.StartsWith('@');

    // Nobody has signed in yet, so an email address must not reveal whose it is.
    private static async Task<ActorAccount?> FindHintAsync(AccountRepository accounts, OAuthRequest request)
    {
        if (request.LoginHint is not { Length: > 0 } hint || IsEmail(hint))
            return null;
        return await accounts.GetAccountAsync(hint.TrimStart('@'), new AvailabilityFlags(true, true));
    }

    private static IResult Return(HttpContext context, ServiceConfig service, OAuthRequest request, string name, string value)
    {
        var fields = new Dictionary<string, string?> { ["iss"] = service.PublicUrl, ["state"] = request.State, [name] = value };
        var target = QueryHelpers.AddQueryString(request.RedirectUri, fields);
        if (request.ResponseMode == "fragment")
            target = request.RedirectUri + "#" + QueryHelpers.AddQueryString("", fields).TrimStart('?');

        // 303, so that the browser doesn't send the form on to the app.
        OAuthPages.SetHeaders(context, null);
        context.Response.Headers.Location = target;
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    private static string? Text(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return value.Trim();
    }

    private static OAuthException Invalid(string description) => new("invalid_request", description);
}
