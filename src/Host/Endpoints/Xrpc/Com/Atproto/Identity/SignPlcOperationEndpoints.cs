using System.Buffers.Text;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Core.Did;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Identity;

public static class SignPlcOperationEndpoints
{
    public static RouteGroupBuilder MapSignPlcOperationEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.identity.signPlcOperation", HandleAsync).WithMetadata(new AccessFullAttribute());
        return group;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        SignPlcOperationRequest request,
        AccountRepository accountRepository,
        PlcClient plcClient,
        SecretsConfig secretsConfig,
        ServiceConfig service,
        ActorKemKeys kemKeys,
        ILogger<Program> logger)
    {
        var did = context.GetAuthOutput().AccessCredentials.Did;
        if (string.IsNullOrWhiteSpace(request.Token))
            throw new XRPCError(new InvalidRequestErrorDetail("email confirmation token required to sign PLC operations"));

        if (!did.StartsWith("did:plc:", StringComparison.Ordinal))
            throw new XRPCError(new InvalidRequestErrorDetail("Only a did:plc identity has PLC operations."));

        await accountRepository.AssertValidEmailTokenAsync(did, request.Token, EmailToken.EmailTokenPurpose.plc_operation);

        (AtProtoOp Operation, string Cid)? last;
        try
        {
            last = await plcClient.GetCurrentOperationAsync(did, context.RequestAborted);
        }
        catch (Exception e) when (!context.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(e, "Failed to read the PLC log of {Did}", did);
            throw new XRPCError(ResponseType.UpstreamFailure, new ErrorDetail("UpstreamFailure", "Could not read the DID's last operation."));
        }

        if (last is not { } current)
            throw new XRPCError(new InvalidRequestErrorDetail("The DID has no operation that can be updated."));

        var operation = new AtProtoOp
        {
            Type = "plc_operation",
            RotationKeys = request.RotationKeys ?? current.Operation.RotationKeys,
            AlsoKnownAs = request.AlsoKnownAs ?? current.Operation.AlsoKnownAs,
            VerificationMethods = request.VerificationMethods ?? current.Operation.VerificationMethods,
            Services = request.Services ?? current.Operation.Services,
            Prev = current.Cid
        };
        // An account that moves away takes the key of its new server.
        if (operation.Services.TryGetValue("atproto_pds", out var pds) &&
            string.Equals(pds.Endpoint.TrimEnd('/'), service.PublicUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            kemKeys.AssertPreserved(did, operation.VerificationMethods.GetValueOrDefault(SpaceKem.VerificationMethod));

        // Used up only now, so that a refused request can be corrected without a new email.
        await accountRepository.ConsumeEmailTokenAsync(did, request.Token, EmailToken.EmailTokenPurpose.plc_operation);
        var signed = new SignedOp<AtProtoOp>
        {
            Op = operation,
            Sig = Base64Url.EncodeToString(secretsConfig.PlcRotationKey.Sign(CanonicalDagCbor.Encode(operation.ToCborObject())))
        };
        return Results.Text($$"""{"operation":{{signed.ToCborObject().ToJSONString()}}}""", "application/json");
    }
}

public class SignPlcOperationRequest
{
    public string? Token { get; set; }
    public string[]? RotationKeys { get; set; }
    public string[]? AlsoKnownAs { get; set; }
    public Dictionary<string, string>? VerificationMethods { get; set; }
    public Dictionary<string, Service>? Services { get; set; }
}
