using BlueNilePds.Core.Crypto;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.Config;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Identity;

public static class GetRecommendedDidCredentialsEndpoints
{
    public static RouteGroupBuilder MapGetRecommendedDidCredentialsEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("com.atproto.identity.getRecommendedDidCredentials", Handle).WithMetadata(new AccessPrivilegedAttribute());
        return group;
    }

    private static IResult Handle(
        HttpContext context,
        ActorRepositoryProvider actorRepositoryProvider,
        SecretsConfig secretsConfig, ActorKemKeys kemKeys)
    {
        var auth = context.GetAuthOutput();
        var did = auth.AccessCredentials.Did;

        var signingKey = actorRepositoryProvider.KeyPair(did);
        var rotationKeyDid = secretsConfig.PlcRotationKey.Did();

        return Results.Ok(new
        {
            rotationKeys = new[] { rotationKeyDid },
            signingKey = signingKey.Did(),
            verificationMethods = new Dictionary<string, string>
            {
                ["atproto"] = signingKey.Did(),
                [SpaceKem.VerificationMethod] = kemKeys.GetPendingKey(did) ?? kemKeys.EnsureLocalKey(did)
            }
        });
    }
}
