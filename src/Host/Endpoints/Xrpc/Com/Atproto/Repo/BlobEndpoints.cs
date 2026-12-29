using BlueNilePds.Pds.ActorStore;
using BlueNilePds.Pds.AccountManager;
using BlueNilePds.Pds.ActorStore.Db;
using BlueNilePds.Host.Configuration;
using BlueNilePds.Host.Middleware;
using CarpaNet.Blob;
using BlueNilePds.Core.CID;
using BlueNilePds.Pds.Xrpc;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Repo;

public static class BlobEndpoints
{
    public static RouteGroupBuilder MapBlobEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.repo.uploadBlob", HandleAsync).WithMetadata(new AccessStandardAttribute()).RequireRateLimiting("repo-write");
        return group;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext context,
        ServerConfig serverConfig,
        ServerEnvironment environment,
        AccountRepository accounts,
        ActorRepositoryProvider actorRepositoryProvider,
        ILogger<Program> logger)
    {
        var auth = context.GetAuthOutput();
        var did = auth.AccessCredentials.Did;
        var account = await accounts.GetAccountAsync(did, new(true, true));
        if (account is null || account.SoftDeleted || account.SuspendedAt is not null)
            throw new XRPCError(ResponseType.Forbidden, new ErrorDetail(account is null ? "AccountNotFound" :
                account.SoftDeleted ? "AccountTakenDown" : "AccountSuspended", "The account is unavailable."));
        var staging = account.DeactivatedAt is not null;
        if (staging && (!environment.PDS_ACCEPTING_REPO_IMPORTS ||
            (!auth.AccessCredentials.IsOAuth && auth.AccessCredentials.Scope != AuthVerifier.ScopeMap[AuthVerifier.AuthScope.Access])))
            throw Deactivated();

        var userSuppliedContentLength = context.Request.ContentLength;
        if (userSuppliedContentLength is null)
            throw new XRPCError(new InvalidRequestErrorDetail("Content-Length header is required"));

        if (userSuppliedContentLength > serverConfig.Service.BlobUploadLimitInBytes)
            throw new XRPCError(new InvalidRequestErrorDetail(
                $"Blob size exceeds maximum upload size of {serverConfig.Service.BlobUploadLimitInBytes} bytes"));

        var userSuppliedContentType = context.Request.ContentType;
        if (string.IsNullOrEmpty(userSuppliedContentType))
            throw new XRPCError(new InvalidRequestErrorDetail("Content-Type header is required"));

        var cancellationToken = context.RequestAborted;
        var fileStream = context.Request.Body;

        await using var actorRepo = actorRepositoryProvider.Open(did);
        if (auth.AccessCredentials.Member is { } member)
            await actorRepo.Spaces.RequireGroupMemberAsync(member.Did, null, cancellationToken);

        var key = await actorRepo.Repo.Blob.BlobStore.PutTempAsync(fileStream, cancellationToken);
        Blob blob;
        bool shouldMoveToPermanent;
        var kept = false;
        try
        {
            var blobMetaData = await actorRepo.Repo.Blob.GenerateTempBlobMetadataAsync(key, userSuppliedContentType);

            // The type stored may be the one found in the file, not the one the request named.
            OAuthAccess.RequireBlob(auth.AccessCredentials, blobMetaData.MimeType);

            if (blobMetaData.Size != userSuppliedContentLength)
                throw new XRPCError(new InvalidRequestErrorDetail("Uploaded blob size does not match Content-Length header"));

            if (blobMetaData.Size > serverConfig.Service.BlobUploadLimitInBytes)
                throw new XRPCError(new InvalidRequestErrorDetail(
                    $"Blob size exceeds maximum upload size of {serverConfig.Service.BlobUploadLimitInBytes} bytes"));

            (blob, shouldMoveToPermanent, kept) = await actorRepo.TransactRepoAsync<(Blob Blob, bool Move, bool Kept)>(async repo =>
            {
                var alreadyExisting = await actorRepo.Repo.Blob.GetBlobAsync(blobMetaData.Cid);
                var isReferenced = await actorRepo.Repo.Blob.HasBlobReferencesAsync(blobMetaData.Cid);
                // While an account moves here, only the files its imported records name.
                if (staging && !isReferenced)
                    throw Deactivated();

                if (alreadyExisting is not null)
                {
                    if (!string.IsNullOrEmpty(alreadyExisting.TakedownRef))
                        throw new XRPCError(new InvalidRequestErrorDetail("BlobTakedown", "Blob has been taken down and cannot be re-uploaded"));

                    if (alreadyExisting.Status == BlobStatus.Permanent)
                        return (alreadyExisting, false, false);
                    else if (alreadyExisting.Status == BlobStatus.Temporary)
                    {
                        await actorRepo.Repo.Blob.UpdateBlobAsync(blobMetaData.Cid, b => { b.CreatedAt = DateTime.UtcNow; });
                        return (alreadyExisting, false, false);
                    }
                    else
                    {
                        await actorRepo.Repo.Blob.UpdateBlobAsync(blobMetaData.Cid, b =>
                        {
                            b.Status = isReferenced ? BlobStatus.Permanent : BlobStatus.Temporary;
                            b.TempKey = key;
                            b.MimeType = blobMetaData.MimeType;
                            b.Size = (int)blobMetaData.Size;
                            b.CreatedAt = DateTime.UtcNow;
                        });
                        return (alreadyExisting, isReferenced, true);
                    }
                }
                else
                {
                    var newBlob = new Blob
                    {
                        Cid = blobMetaData.Cid.ToString(),
                        MimeType = blobMetaData.MimeType,
                        Size = (int)blobMetaData.Size,
                        TempKey = key,
                        Status = isReferenced ? BlobStatus.Permanent : BlobStatus.Temporary,
                        CreatedAt = DateTime.UtcNow
                    };
                    await actorRepo.Repo.Blob.SaveBlobRecordAsync(newBlob);
                    return (newBlob, isReferenced, true);
                }
            });
        }
        finally
        {
            if (!kept)
                await DeleteTempAsync();
        }

        if (shouldMoveToPermanent)
            await actorRepo.Repo.Blob.BlobStore.MakePermanentAsync(key, Cid.FromString(blob.Cid));

        return Results.Ok(new UploadBlobResponse
        {
            Blob = new BlobRef
            {
                Ref = new BlobLink { Link = blob.Cid },
                MimeType = blob.MimeType,
                Size = blob.Size,
            }
        });

        async Task DeleteTempAsync()
        {
            try
            {
                await actorRepo.Repo.Blob.BlobStore.DeleteTempAsync(key);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Failed to delete an unused upload of {Did}", did);
            }
        }
    }

    private static XRPCError Deactivated() =>
        new(ResponseType.Forbidden, new ErrorDetail("AccountDeactivated", "The account has been deactivated."));

    public record BlobMetaDataResponse(string MimeType, int Size, string Cid);
}
