using BlueNilePds.Host.Services.OAuth;
using System.Text.Json;
using BlueNilePds.Core.Common;
using BlueNilePds.Core.Crypto;
using BlueNilePds.Core.Did;
using BlueNilePds.Core.Identity;
using BlueNilePds.Pds.ActorStore.Spaces;
using BlueNilePds.Pds.Config;
using DidDoc = BlueNilePds.Core.CommonWeb.DidDoc;

namespace BlueNilePds.Host.Services;

public sealed record SpaceKemEnrollmentResult(string Did, string Status, string? KemKey);

public sealed class SpaceKemEnrollment(ActorKemKeys keys, IdResolver identities, PlcClient plc,
    SecretsConfig secrets, ServiceConfig service, IDidCache didCache, PublicMetadataClient metadata)
{
    // Operator requests share one publication slot so concurrent sweeps do not race local rotation.
    private static readonly SemaphoreSlim PublicationSlot = new(1, 1);

    public async Task<SpaceKemEnrollmentResult> ReconcileAsync(string did, string? rotateFrom = null,
        CancellationToken cancellationToken = default)
    {
        await PublicationSlot.WaitAsync(cancellationToken);
        try
        {
            var document = did.StartsWith("did:web:", StringComparison.Ordinal)
                ? await metadata.ResolveWebDidAsync(did, cancellationToken)
                : await identities.DidResolver.ResolveAsync(did, forceRefresh: true);
            if (document is null)
                return new(did, "identityUnavailable", null);

            if (!string.Equals(DidDoc.GetPdsEndpoint(document)?.TrimEnd('/'), service.PublicUrl.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase))
                return new(did, "notHostedHere", null);

            string? published = PublishedKey(document);
            var confirmed = keys.ConfirmPublication(did, published);
            var pending = keys.GetPendingKey(did);
            if (rotateFrom is not null && rotateFrom != published)
                return new(did, confirmed ? "published" : "keyChanged", published);
            if (confirmed && rotateFrom is null && pending is null)
                return new(did, "published", published);
            if (!confirmed && published is not null && pending is null && rotateFrom is null)
                return new(did, "controllerActionRequired", keys.EnsureLocalKey(did));

            var target = pending ?? (rotateFrom is null ? keys.EnsureLocalKey(did) : keys.StageRotation(did));
            if (!did.StartsWith("did:plc:", StringComparison.Ordinal))
                return new(did, "controllerActionRequired", target);

            var head = await plc.GetCurrentOperationAsync(did, cancellationToken);
            var signer = secrets.PlcRotationKey;
            if (head is null || !head.Value.Operation.RotationKeys.Contains(signer.Did(), StringComparer.Ordinal))
                return new(did, "controllerActionRequired", target);

            var prior = head.Value.Operation;
            if (!prior.Services.TryGetValue("atproto_pds", out var pds) ||
                !string.Equals(pds.Endpoint.TrimEnd('/'), service.PublicUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return new(did, "notHostedHere", null);

            if (prior.VerificationMethods.GetValueOrDefault(SpaceKem.VerificationMethod) != target)
            {
                var methods = new Dictionary<string, string>(prior.VerificationMethods)
                    { [SpaceKem.VerificationMethod] = target };
                var operation = new AtProtoOp
                {
                    Type = prior.Type,
                    VerificationMethods = methods,
                    RotationKeys = prior.RotationKeys,
                    AlsoKnownAs = prior.AlsoKnownAs,
                    Services = prior.Services,
                    Prev = head.Value.Cid
                };
                var signature = System.Buffers.Text.Base64Url.EncodeToString(
                    signer.Sign(CanonicalDagCbor.Encode(operation.ToCborObject())));
                await plc.SendOperationAsync(did, new SignedOp<AtProtoOp> { Op = operation, Sig = signature });
            }

            await didCache.ClearEntryAsync(did);
            var refreshed = await identities.DidResolver.ResolveAsync(did, forceRefresh: true);
            var observed = refreshed is null ? null : PublishedKey(refreshed);
            return new(did, keys.ConfirmPublication(did, observed) && observed == target
                ? "published" : "awaitingPublication", target);
        }
        finally
        {
            PublicationSlot.Release();
        }
    }

    private static string? PublishedKey(BlueNilePds.Core.CommonWeb.DidDocument document) =>
        DidDoc.GetVerificationMaterial(document, SpaceKem.VerificationMethod) is { } material
            ? "did:key:" + material.publicKeyMultibase : null;
}
