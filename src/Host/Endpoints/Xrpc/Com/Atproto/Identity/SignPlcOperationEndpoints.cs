using BlueNilePds.Core.Crypto;
using BlueNilePds.Pds.ActorStore.Spaces;
using System.Text.Json;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.Config;
using PeterO.Cbor;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Identity;

public static class SignPlcOperationEndpoints
{
    public static RouteGroupBuilder MapSignPlcOperationEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.identity.signPlcOperation", Handle).WithMetadata(new AccessPrivilegedAttribute());
        return group;
    }

    private static IResult Handle(
        HttpContext context,
        SignPlcOperationRequest request,
        SecretsConfig secretsConfig, ActorKemKeys kemKeys)
    {
        var auth = context.GetAuthOutput();

        if (request.Operation == null)
            throw new XRPCError(new InvalidRequestErrorDetail("operation is required"));

        var rotationKey = secretsConfig.PlcRotationKey;
        var opJson = JsonSerializer.Serialize(request.Operation);
        var cborOp = CBORObject.FromJSONString(opJson);

        if (!cborOp.ContainsKey("prev") || cborOp["prev"].IsNull)
            throw new XRPCError(new InvalidRequestErrorDetail("operation must include a 'prev' field"));

        var methods = cborOp.ContainsKey("verificationMethods") ? cborOp["verificationMethods"] : null;
        var proposedKey = methods?.Type == CBORType.Map && methods.ContainsKey(SpaceKem.VerificationMethod)
            ? methods[SpaceKem.VerificationMethod] : null;
        kemKeys.AssertPreserved(auth.AccessCredentials.Did, proposedKey?.Type == CBORType.TextString ? proposedKey.AsString() : null);

        var sigBytes = rotationKey.Sign(cborOp.EncodeToBytes());
        var sig = Convert.ToBase64String(sigBytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        var result = new Dictionary<string, object?>(request.Operation)
        {
            ["sig"] = sig
        };

        return Results.Ok(result);
    }
}

public class SignPlcOperationRequest
{
    public Dictionary<string, object?>? Operation { get; set; }
}
