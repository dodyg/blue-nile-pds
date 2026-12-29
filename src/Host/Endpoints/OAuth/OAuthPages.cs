using System.Net;
using System.Text;
using System.Text.Json;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Services.OAuth;

namespace BlueNilePds.Host.Endpoints.OAuth;

/// <summary>The page where a person signs in and decides what an app may do. Plain HTML without scripts, cookies or outside resources.</summary>
public static class OAuthPages
{
    private const string Style = """
        :root{color-scheme:light dark;--back:#f4f5f7;--card:#fff;--text:#16191d;--soft:#565e68;--line:#d5d9de;--main:#1558b0;--on:#fff;--bad:#b3261e}
        @media(prefers-color-scheme:dark){:root{--back:#101214;--card:#1a1d21;--text:#eceef0;--soft:#a5adb6;--line:#353b42;--main:#8ab8f5;--on:#0b1a2c;--bad:#ffb4ab}}
        *{box-sizing:border-box}body{margin:0;background:var(--back);color:var(--text);font:16px/1.5 system-ui,sans-serif}
        main{max-width:28rem;margin:0 auto;padding:1.5rem 1rem}section{background:var(--card);border:1px solid var(--line);border-radius:.75rem;padding:1.5rem}
        h1{font-size:1.375rem;line-height:1.3;margin:0 0 .5rem}h2{font-size:1rem;margin:1.25rem 0 .25rem}p{margin:.5rem 0}ul{margin:.25rem 0;padding-left:1.25rem}li{margin:.25rem 0;overflow-wrap:anywhere}
        .soft{color:var(--soft);font-size:.875rem;overflow-wrap:anywhere}.bad{color:var(--bad)}code{font-size:.8125rem;overflow-wrap:anywhere}summary{cursor:pointer;margin-top:1rem}
        label{display:block;font-weight:600;margin-top:1rem}input{width:100%;font:inherit;color:inherit;background:transparent;border:1px solid var(--soft);border-radius:.5rem;padding:.625rem .75rem;margin-top:.25rem}
        button{font:inherit;font-weight:600;min-height:2.75rem;padding:.5rem 1.25rem;border-radius:.5rem;border:1px solid var(--soft);background:transparent;color:inherit;cursor:pointer}
        a.main{display:inline-block;font-weight:600;padding:.625rem 1.25rem;border-radius:.5rem;background:var(--main);color:var(--on);text-decoration:none;overflow-wrap:anywhere}button.main{background:var(--main);border-color:var(--main);color:var(--on)}.row{display:flex;flex-wrap:wrap;gap:.75rem;margin-top:1.5rem}:focus-visible{outline:3px solid var(--main);outline-offset:2px}
        """;

    public static void SetHeaders(HttpContext context, string? redirect)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XFrameOptions = "DENY";
        headers.XContentTypeOptions = "nosniff";

        // Browsers apply form-action to where the answer redirects, so the app's address has to be in it.
        var target = "";
        if (redirect is not null && Uri.TryCreate(redirect, UriKind.Absolute, out var uri))
        {
            target = " " + uri.Scheme + ":";
            if (uri.Scheme is "http" or "https")
                target = " " + uri.GetLeftPart(UriPartial.Authority);
        }

        headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'unsafe-inline'; form-action 'self'{target}; frame-ancestors 'none'; base-uri 'none'";
    }

    public static IResult Problem(HttpContext context, ServerEnvironment environment, string message)
    {
        SetHeaders(context, null);
        return Page(environment, "Can't continue", $"<h1>Can't continue</h1><p>{E(message)}</p>", StatusCodes.Status400BadRequest);
    }

    public static IResult Consent(HttpContext context, ServerEnvironment environment, OAuthClient client, bool trusted, string requestUri, OAuthRequest request,
        string? handle, string? identifier, string? problem)
    {
        SetHeaders(context, request.RedirectUri);
        var html = new StringBuilder();
        html.Append($"<h1>{E(Name(client, trusted))} wants to use your account</h1><p class=\"soft\">{E(client.Id)}</p>");
        List(html, "It will be able to", Describe(request));
        Details(html, request.Scope);

        html.Append(Form("/oauth/authorize/consent", client, requestUri));
        if (problem is not null)
            html.Append($"<p class=\"bad\" role=\"alert\">{E(problem)}</p>");
        if (handle is not null)
            html.Append($"<p>Signing in as <strong>@{E(handle)}</strong></p><input type=\"hidden\" name=\"identifier\" value=\"{E(handle)}\">");
        else
            html.Append($"<label for=\"identifier\">Handle or email</label><input id=\"identifier\" name=\"identifier\" autocomplete=\"username\" autocapitalize=\"none\" spellcheck=\"false\" value=\"{E(identifier ?? "")}\">");
        html.Append("<label for=\"password\">Password</label><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"current-password\">");
        html.Append("<div class=\"row\"><button class=\"main\" name=\"decision\" value=\"approve\">Allow</button><button name=\"decision\" value=\"deny\">Cancel</button></div></form>");

        var status = StatusCodes.Status200OK;
        if (problem is not null)
            status = StatusCodes.Status400BadRequest;
        return Page(environment, "Allow an app", html.ToString(), status);
    }

    /// <summary>The first step for a group: the handle, and then the password when the account is here.</summary>
    public static IResult Member(HttpContext context, ServerEnvironment environment, OAuthClient client, bool trusted, string requestUri, OAuthRequest request, string group,
        string? identifier, string? problem)
    {
        SetHeaders(context, request.RedirectUri);
        var html = new StringBuilder();
        html.Append($"<h1>{E(Name(client, trusted))} wants to use @{E(group)}</h1><p class=\"soft\">{E(client.Id)}</p>");
        html.Append("<p>This account is a group. Sign in with your own account, and you'll see what your roles let you allow.</p>");
        html.Append(Form("/oauth/authorize/member", client, requestUri));
        if (problem is not null)
            html.Append($"<p class=\"bad\" role=\"alert\">{E(problem)}</p>");
        if (identifier is null)
            html.Append("<label for=\"identifier\">Your handle</label><input id=\"identifier\" name=\"identifier\" autocomplete=\"username\" autocapitalize=\"none\" spellcheck=\"false\">");
        else
            html.Append($"<p>Signing in as <strong>{E(identifier)}</strong></p><input type=\"hidden\" name=\"identifier\" value=\"{E(identifier)}\">" +
                "<label for=\"password\">Password</label><input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"current-password\">");
        html.Append("<div class=\"row\"><button class=\"main\">Continue</button><button name=\"decision\" value=\"deny\" formaction=\"/oauth/authorize/consent\">Cancel</button></div></form>");

        var status = StatusCodes.Status200OK;
        if (problem is not null)
            status = StatusCodes.Status400BadRequest;
        return Page(environment, "Sign in", html.ToString(), status);
    }

    public static IResult GroupConsent(HttpContext context, ServerEnvironment environment, OAuthClient client, bool trusted, string requestUri, GroupOffer offer, string group, string ticket)
    {
        SetHeaders(context, offer.Request.RedirectUri);
        var html = new StringBuilder();
        html.Append($"<h1>{E(Name(client, trusted))} wants to use @{E(group)}</h1><p class=\"soft\">{E(client.Id)}</p>");
        List(html, "As the group, it will be able to", Describe(offer.Request));
        if (offer.Withheld.Length > 0)
            List(html, "It asked for this too, but your roles don't allow it", Describe(offer.Request with { Scope = string.Join(' ', offer.Withheld), Sets = [] }).Skip(1));
        html.Append("<p class=\"soft\">It can never do more than your roles in the group allow at that moment.</p>");
        Details(html, offer.Request.Scope);
        html.Append(Form("/oauth/authorize/consent", client, requestUri));
        html.Append($"<input type=\"hidden\" name=\"ticket\" value=\"{E(ticket)}\">");
        html.Append("<div class=\"row\"><button class=\"main\" name=\"decision\" value=\"approve\">Allow</button><button name=\"decision\" value=\"deny\">Cancel</button></div></form>");
        return Page(environment, "Allow an app", html.ToString(), StatusCodes.Status200OK);
    }

    // A link instead of a redirect, because browsers apply the page's form-action to redirects and the other server's own ones can't be known here.
    public static IResult Elsewhere(HttpContext context, ServerEnvironment environment, string identifier, string location)
    {
        SetHeaders(context, null);
        var host = new Uri(location).Host;
        return Page(environment, "Sign in", $"<h1>Sign in at {E(host)}</h1><p>{E(identifier)} has its account there. You'll come back here afterwards.</p>" +
            $"<div class=\"row\"><a class=\"main\" href=\"{E(location)}\">Continue to {E(host)}</a></div>", StatusCodes.Status200OK);
    }

    // Anyone can claim any name, so only apps this server's operator trusts are shown by theirs.
    private static string Name(OAuthClient client, bool trusted)
    {
        if (client.IsLoopback)
            return "An app on your computer";
        if (trusted && client.Name is { Length: > 0 } name)
            return name;
        return new Uri(client.Id).Host;
    }

    private static string Form(string action, OAuthClient client, string requestUri) => $"<form method=\"post\" action=\"{action}\">" +
        $"<input type=\"hidden\" name=\"client_id\" value=\"{E(client.Id)}\"><input type=\"hidden\" name=\"request_uri\" value=\"{E(requestUri)}\">";

    private static void List(StringBuilder html, string title, IEnumerable<string> lines)
    {
        html.Append($"<h2>{E(title)}</h2><ul>");
        foreach (var line in lines)
            html.Append($"<li>{E(line)}</li>");
        html.Append("</ul>");
    }

    private static void Details(StringBuilder html, string scope)
    {
        html.Append("<details><summary>Technical details</summary><ul>");
        foreach (var item in scope.Split(' '))
            html.Append($"<li><code>{E(item)}</code></li>");
        html.Append("</ul></details>");
    }

    private static IResult Page(ServerEnvironment environment, string title, string body, int status) => Results.Content($"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex">
        <title>{E(title)} - {E(environment.PDS_SERVICE_NAME)}</title><style>{Style}</style></head><body><main><p class="soft">{E(environment.PDS_SERVICE_NAME)}</p><section>{body}</section></main></body></html>
        """, "text/html; charset=utf-8", Encoding.UTF8, status);

    private static IEnumerable<string> Describe(OAuthRequest request)
    {
        yield return "Know which account is yours";

        var sets = request.Sets.Select(set => JsonSerializer.Deserialize<SpacePermissionSetConsent>(set)!).ToArray();
        foreach (var set in sets)
        {
            var title = set.Title ?? set.Id;
            if (set.Detail is not null)
                title += ": " + set.Detail;
            yield return $"{title} ({set.Id})";
        }

        // What a set holds is described by the set.
        foreach (var scope in request.Scope.Split(' '))
        {
            switch (scope)
            {
                case "transition:generic":
                    yield return "Create, change and delete all your public records, upload files, and use other services as you";
                    break;
                case "transition:chat.bsky":
                    yield return "Read and send your direct messages";
                    break;
                case "transition:email":
                    yield return "See your email address";
                    break;
            }

            if (OAuthPermission.Parse(scope) is { } permission)
                yield return Describe(permission);
            if (SpacePermission.Parse(scope) is { } space)
                yield return Describe(space, scope);
        }
    }

    private static string Describe(OAuthPermission permission)
    {
        switch (permission.Resource)
        {
            case "repo":
                var actions = "Create, change and delete";
                if (permission["action"].Count > 0)
                    actions = Join(permission["action"].Select(action => action.Replace("update", "change")));
                if (permission["collection"].Contains("*"))
                    return $"{Capital(actions)} all your public records";
                return $"{Capital(actions)} these public records: {string.Join(", ", permission["collection"])}";
            case "rpc":
                var methods = string.Join(", ", permission["lxm"]);
                if (methods == "*")
                    methods = "everything";
                var service = permission["aud"][0];
                if (service == "*")
                    service = "any service";
                return $"Use {service} as you, for: {methods}";
            case "blob":
                if (permission["accept"].Contains("*/*"))
                    return "Upload files";
                return $"Upload files of these types: {string.Join(", ", permission["accept"])}";
            case "account" when permission["attr"][0] == "email":
                if (permission["action"].Contains("manage"))
                    return "See and change your email address";
                return "See your email address";
            case "account":
                if (permission["action"].Contains("manage"))
                    return "Replace everything in your public records";
                return "See the state of your account's data";
            default:
                if (permission["attr"][0] == "*")
                    return "Change your handle, and the keys that control your account";
                return "Change your handle";
        }
    }

    private static string Describe(SpacePermission space, string scope)
    {
        var type = $"spaces of type {space.SpaceType}";
        if (space.SpaceType == "*")
            type = "spaces of every type";
        var owner = $"owned by {space.Authority}";
        if (space.Authority == "self")
            owner = "your account owns";
        if (space.Authority == "*")
            owner = "you have access to";

        var actions = new List<string>();
        foreach (var (action, words) in new[] { (SpaceAction.Read, "read"), (SpaceAction.Create, "create in"), (SpaceAction.Update, "change"), (SpaceAction.Delete, "delete from") })
        {
            if (space.Has(action))
                actions.Add(words);
        }

        if (actions.Count == 0)
            actions.Add("read your own part of");
        var text = $"{Capital(Join(actions))} private {type} {owner}";
        if (space.Key != "*")
            text += $", only the one named {space.Key}";
        if (space.Management.Count > 0)
            text += ", and manage those spaces and who may enter";
        return text;
    }

    private static string Join(IEnumerable<string> words)
    {
        var list = words.ToArray();
        if (list.Length < 2)
            return list[0];
        return string.Join(", ", list[..^1]) + " and " + list[^1];
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];
    private static string E(string value) => WebUtility.HtmlEncode(value);
}
