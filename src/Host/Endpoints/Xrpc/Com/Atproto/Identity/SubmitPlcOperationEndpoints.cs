using BlueNilePds.Core.Crypto;
using BlueNilePds.Pds.ActorStore.Spaces;
using System.Text.Json;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Core.Did;
using PeterO.Cbor;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Core.Identity;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Sequencer;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Identity;

public static class SubmitPlcOperationEndpoints
{
    public static RouteGroupBuilder MapSubmitPlcOperationEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.identity.submitPlcOperation", HandleAsync).WithMetadata(new AccessFullAttribute());
        return group;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        SubmitPlcOperationRequest request,
        PlcClient plcClient, ActorKemKeys kemKeys,
        AccountRepository accounts,
        ActorRepositoryProvider actors,
        SecretsConfig secrets,
        ServiceConfig service,
        IdentityConfig identity,
        SequencerRepository sequencer,
        IDidCache didCache,
        ILogger<Program> logger)
    {
        var auth = context.GetAuthOutput();
        var did = auth.AccessCredentials.Did;

        if (request.Operation == null)
            throw new XRPCError(new InvalidRequestErrorDetail("operation is required"));

        try
        {
            var opJson = JsonSerializer.Serialize(request.Operation);
            var cborOp = CBORObject.FromJSONString(opJson);

            var sig = request.Operation.TryGetValue("sig", out var sigObj) ? sigObj?.ToString() : null;
            if (sig == null)
                throw new XRPCError(new InvalidRequestErrorDetail("operation must include a 'sig' field"));

            var op = AtProtoOp.FromCborObject(cborOp);
            var account = await accounts.GetAccountAsync(did, new AvailabilityFlags(false, true));
            // As in the reference PDS: only an operation that keeps or brings the account here. A move away is submitted at the new server.
            if (!op.RotationKeys.Contains(identity.EntrywayPlcRotationKey ?? secrets.PlcRotationKey.Did()))
                throw new XRPCError(new InvalidRequestErrorDetail("Rotation keys do not include server's rotation key"));
            var pds = op.Services.GetValueOrDefault("atproto_pds");
            if (pds?.Type != "AtprotoPersonalDataServer")
                throw new XRPCError(new InvalidRequestErrorDetail("Incorrect type on atproto_pds service"));
            if (pds.Endpoint != service.PublicUrl)
                throw new XRPCError(new InvalidRequestErrorDetail("Incorrect endpoint on atproto_pds service"));
            if (op.VerificationMethods.GetValueOrDefault("atproto") != actors.KeyPair(did).Did())
                throw new XRPCError(new InvalidRequestErrorDetail("Incorrect signing key"));
            if (!string.IsNullOrEmpty(account?.Handle) && op.AlsoKnownAs.FirstOrDefault() != "at://" + account.Handle)
                throw new XRPCError(new InvalidRequestErrorDetail("Incorrect handle in alsoKnownAs"));
            kemKeys.AssertPreserved(did, op.VerificationMethods.GetValueOrDefault(SpaceKem.VerificationMethod));
            var signedOp = new SignedOp<AtProtoOp> { Op = op, Sig = sig };

            await plcClient.SendOperationAsync(did, signedOp);
            await sequencer.SequenceIdentityEventAsync(did, account?.Handle ?? Constants.INVALID_HANDLE);
        }
        catch (XRPCError)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Failed to submit PLC operation for {did}", did);
            throw new XRPCError(new InvalidRequestErrorDetail("Failed to submit PLC operation"));
        }

        try
        {
            await didCache.ClearEntryAsync(did);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to clear DID cache for {Did}", did);
        }

        return Results.Ok();
    }
}

public class SubmitPlcOperationRequest
{
    public Dictionary<string, object?>? Operation { get; set; }
}
