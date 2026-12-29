using BlueNilePds.Host.Services;
using BlueNilePds.Core.CommonWeb;
using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.AccountManager.Db;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Core.Did;
using BlueNilePds.Core.Handle;
using BlueNilePds.Core.Identity;
using BlueNilePds.Pds.Config;
using BlueNilePds.Pds.Sequencer;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Identity;

public static class UpdateHandleEndpoints
{
    public static RouteGroupBuilder MapUpdateHandleEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.identity.updateHandle", HandleAsync).WithMetadata(new AccessPrivilegedAttribute());
        return group;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        UpdateHandleRequest request,
        AccountRepository accountRepository,
        HandleManager handleManager,
        PlcClient plcClient,
        SpaceAuthorizationService dids,
        SecretsConfig secretsConfig,
        ServiceConfig serviceConfig,
        SequencerRepository sequencer,
        ILogger<Program> logger,
        IDidCache didCache, ActorKemKeys kemKeys, ActorRepositoryProvider actors)
    {
        var auth = context.GetAuthOutput();
        var did = auth.AccessCredentials.Did;

        if (string.IsNullOrWhiteSpace(request.Handle))
            throw new XRPCError(new InvalidRequestErrorDetail("handle is required"));

        var validatedHandle = await handleManager.NormalizeAndValidateHandleAsync(request.Handle, did, false);
        var existingAccount = await accountRepository.GetAccountAsync(validatedHandle, new AvailabilityFlags(true, true));
        if (existingAccount != null && existingAccount.Did != did)
        {
            throw new XRPCError(new HandleNotAvailableErrorDetail($"Handle already taken: {validatedHandle}"));
        }

        try
        {
            await PublishAsync(did, validatedHandle, plcClient, dids, serviceConfig, secretsConfig, kemKeys, actors, context.RequestAborted);
        }
        catch (Exception e) when (e is not XRPCError)
        {
            logger.LogError(e, "Failed to update PLC handle for {did}", did);
            throw new XRPCError(new InvalidRequestErrorDetail("Failed to update PLC handle"), e);
        }

        await accountRepository.UpdateHandleAsync(did, validatedHandle);
        await sequencer.SequenceIdentityEventAsync(did, validatedHandle);

        try
        {
            await didCache.ClearEntryAsync(did);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to clear DID cache for {Did}", did);
        }

        return Results.Ok();
    }

    // Only a did:plc can be changed from here. Any other document is its owner's, who has to put the handle in it first.
    internal static async Task PublishAsync(string did, string handle, PlcClient plcClient, SpaceAuthorizationService dids, ServiceConfig serviceConfig,
        SecretsConfig secretsConfig, ActorKemKeys kemKeys, ActorRepositoryProvider actors, CancellationToken cancellationToken)
    {
        if (did.StartsWith("did:plc:", StringComparison.Ordinal))
        {
            await plcClient.UpdateHandleAsync(did, handle, serviceConfig.PublicUrl, actors.KeyPair(did).Did(), kemKeys.GetPublicKey(did), secretsConfig.PlcRotationKey,
                kemKeys.GetPendingKey(did));
            return;
        }

        DidDocument? document = null;
        try
        {
            document = await dids.ResolveDidAsync(did, true, cancellationToken);
        }
        catch (Exception e) when (SpaceAuthorizationService.IsResolutionFailure(e, cancellationToken))
        {
            // Refused below, like one without the handle.
        }

        if (document is null || !string.Equals(DidDoc.GetHandle(document), handle, StringComparison.OrdinalIgnoreCase))
            throw new XRPCError(new InvalidRequestErrorDetail("DID is not properly configured for handle"));
    }
}

public class UpdateHandleRequest
{
    public string? Handle { get; set; }
}
