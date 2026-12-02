using BlueNilePds.Host.Services;
using BlueNilePds.Host.Middleware;
using BlueNilePds.Pds.Xrpc;
using CarpaNet;

namespace BlueNilePds.Host.Endpoints.Xrpc.Com.Atproto.Server;

public static class ReserveKemKeyEndpoints
{
    public static RouteGroupBuilder MapReserveKemKeyEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("com.atproto.server.reserveKemKey", HandleAsync).RequireRateLimiting("auth-sensitive");
        return group;
    }

    private static async Task<IResult> HandleAsync(HttpContext context, ReserveKemKeyRequest? request, ReservedKemKeyStore keys,
        EntrywayRelayService entryway, AuthVerifier auth)
    {
        if (entryway.IsConfigured)
            await auth.AdminTokenAsync(context);

        if (request?.Did is { } did && (did.Length == 0 || !ATDid.IsValid(did) || did.EndsWith('\n')))
            throw new XRPCError(new InvalidRequestErrorDetail("Invalid DID."));

        return Results.Ok(new { kemKey = await keys.ReserveAsync(request?.Did) });
    }

    public sealed record ReserveKemKeyRequest(string? Did);
}
