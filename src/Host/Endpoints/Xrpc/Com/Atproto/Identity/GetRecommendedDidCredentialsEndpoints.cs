using BlueNilePds.Core.Crypto;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Core.Did;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.Config;
using BlueNilePds.Host.Configuration;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Identity;

public static class GetRecommendedDidCredentialsEndpoints
{
    public static RouteGroupBuilder MapGetRecommendedDidCredentialsEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("com.atproto.identity.getRecommendedDidCredentials", HandleAsync).WithMetadata(new AccessFullAttribute());
        return group;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        ActorRepositoryProvider actorRepositoryProvider,
        AccountRepository accounts,
        ServiceConfig service,
        IdentityConfig identity, SecretsConfig secretsConfig, ActorKemKeys kemKeys, ServerEnvironment environment)
    {
        var auth = context.GetAuthOutput();
        var did = auth.AccessCredentials.Did;

        var signingKey = actorRepositoryProvider.KeyPair(did);
        var methods = new Dictionary<string, string> { ["atproto"] = signingKey.Did() };
        var kemKey = environment.PDS_SPACES_ENABLED
            ? kemKeys.GetPendingKey(did) ?? kemKeys.EnsureLocalKey(did)
            : kemKeys.GetPublicKey(did);
        if (kemKey is not null)
            methods[SpaceKem.VerificationMethod] = kemKey;

        var account = await accounts.GetAccountAsync(did, new AvailabilityFlags(false, true));
        string[]? alsoKnownAs = null;
        if (!string.IsNullOrEmpty(account?.Handle))
            alsoKnownAs = ["at://" + account.Handle];

        return Results.Ok(new
        {
            alsoKnownAs,
            rotationKeys = identity.RotationKeys(secretsConfig.PlcRotationKey.Did()),
            signingKey = signingKey.Did(),
            verificationMethods = methods,
            services = new { atproto_pds = new Service { Type = "AtprotoPersonalDataServer", Endpoint = service.PublicUrl } }
        });
    }
}
