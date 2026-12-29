using System.Security.Cryptography;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Xrpc;
using static BlueNilePds.Pds.ActorStore.Spaces.AuthorityPolicy;

namespace BlueNilePds.Host.Services;

public sealed record SpaceReadAccess(bool AllowTakedownToken = false);

public sealed class SpaceSyncAccess(AuthVerifier auth, AccountRepository accounts, ActorRepositoryProvider actors,
    SpaceCredentialVerifier verifier, SpaceAuthorizationService authorization, ActorKemKeys keys, TimeProvider clock)
{
    public async Task<(ActorRepository Actor, bool Credential)> OpenAsync(HttpContext context, SpaceReference space,
        string repo, CancellationToken ct)
    {
        var header = context.Request.Headers.Authorization.ToString();
        var scheme = header.Split(' ', 2)[0];
        var credential = scheme.Equals("Atproto-Space-Credential", StringComparison.OrdinalIgnoreCase);
        context.Response.Headers.CacheControl = "private, no-store";

        if (credential)
        {
            var audience = context.Request.Headers["Atproto-Space-Audience"].ToString();
            if (audience != repo)
                throw new XRPCError(ResponseType.AuthRequired, "BadSpaceAudience", "The credential audience must match the repo.");

            var verified = await verifier.VerifyRequestAsync(header, audience, context.Request.Headers["Signature-Input"].ToString(),
                context.Request.Headers["Signature"].ToString(), space, repo, authorization.ResolveSigningKeyAsync, IsRevokedAsync, ct);
            if (verified is null)
                throw new XRPCError(ResponseType.AuthRequired, "InvalidCredential", "The space credential or its holder proof is invalid.");
        }
        else if (!await IsAdminAsync(context, scheme))
        {
            var recovery = context.GetEndpoint()?.Metadata.GetMetadata<SpaceReadAccess>()?.AllowTakedownToken == true;
            var output = await auth.ValidateAccessTokenAsync(context, recovery
                ? [AuthVerifier.ScopeMap[AuthVerifier.AuthScope.Access], AuthVerifier.ScopeMap[AuthVerifier.AuthScope.Takendown]]
                : [AuthVerifier.ScopeMap[AuthVerifier.AuthScope.Access]]);
            var access = output.AccessCredentials;
            if (access.Did != repo)
                throw Error("RepoNotFound", "The space repo was not found.");
            if (access.IsOAuth && !access.SpaceGrants.Any(scope =>
                SpacePermission.Parse(scope)?.AllowsAction(access.Did, space, SpaceAction.ReadSelf) == true))
                throw Error("NotAuthorized", "The OAuth grant does not allow reading this space.");
            if (access.Member?.MayReadOwn(space) == false)
                throw GroupMember.Refuse("Forbidden", "Your roles don't let you read this space.");
        }

        var account = await accounts.GetAccountAsync(repo, new(true, true));
        if (account is null || !actors.Exists(repo))
            throw Error("RepoNotFound", "The space repo was not found.");
        if (credential)
        {
            if (account.SoftDeleted)
                throw Error("RepoTakendown", "The repo has been taken down.");
            if (account.SuspendedAt is not null)
                throw Error("RepoSuspended", "The repo has been suspended.");
            if (account.DeactivatedAt is not null)
                throw Error("RepoDeactivated", "The repo has been deactivated.");
        }

        return (actors.Open(repo), credential);

        async Task<bool> IsRevokedAsync(SpaceReference expectedSpace, string id, CancellationToken token)
        {
            if (!actors.Exists(repo))
                return false; // Availability is checked after authentication.
            await using var actor = actors.Open(repo);
            return await actor.Spaces.IsCredentialRevokedAsync(expectedSpace, id, clock.GetUtcNow().ToUnixTimeSeconds(), token);
        }
    }

    public async Task SetMacAsync(HttpContext context, string repo, bool credential,
        Func<string, ECDiffieHellman, SpaceResponseMac> createMac, CancellationToken ct)
    {
        context.Response.Headers.AppendCommaSeparatedValues("Vary", "Accept-Signature");
        var request = context.Request.Headers["Accept-Signature"].ToString();
        if (request.Length == 0 && !credential)
            return;
        if (request.Length is 0 or > 512)
            throw Error("InvalidSpaceMac", "Expected a supported Accept-Signature header.");

        SpaceResponseMac mac;
        try
        {
            using var key = await OpenPublishedKeyAsync(repo, false, ct) ?? await OpenPublishedKeyAsync(repo, true, ct);
            if (key is null)
                throw Error("InvalidSpaceMac", "The repo has no published KEM key.");
            mac = createMac(request, key);
        }
        catch (Exception e) when (SpaceAuthorizationService.IsResolutionFailure(e, ct) || e is CryptographicException)
        {
            throw Error("InvalidSpaceMac", "The requested space MAC could not be produced.");
        }

        context.Response.Headers[mac.CoveredHeader] = mac.CoveredValue;
        context.Response.Headers["Signature-Input"] = mac.SignatureInput;
        context.Response.Headers["Signature"] = mac.Signature;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.AppendCommaSeparatedValues("Access-Control-Expose-Headers",
                mac.CoveredHeader, "Signature-Input", "Signature");
            return Task.CompletedTask;
        });
    }

    private async Task<ECDiffieHellman?> OpenPublishedKeyAsync(string repo, bool fresh, CancellationToken ct)
    {
        var document = await authorization.ResolveDidAsync(repo, fresh, ct);
        var method = document is null ? null : DidDoc.GetVerificationMaterial(document, SpaceKem.VerificationMethod);
        return method is null ? null : keys.OpenPublished(repo, "did:key:" + method.Value.publicKeyMultibase);
    }

    private async Task<bool> IsAdminAsync(HttpContext context, string scheme)
    {
        if (scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
        {
            await auth.AdminTokenAsync(context);
            return true;
        }
        if (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await auth.AdminTokenAsync(context);
                return true;
            }
            catch (XRPCError e) when (e.Status == ResponseType.AuthRequired)
            {
                // Ordinary bearer sessions use the account verifier below.
            }
        }
        return false;
    }
}
