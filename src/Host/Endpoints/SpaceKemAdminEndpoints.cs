using BlueNilePds.Host.Middleware;
using BlueNilePds.Host.Services;
using BlueNilePds.Pds.AccountManager.Db;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Host.Endpoints;

public static class SpaceKemAdminEndpoints
{
    public static void MapSpaceKemAdminEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("spaces/kem/enroll", EnrollAsync).WithMetadata(new AdminTokenAttribute());
        group.MapPost("spaces/kem/rotate", RotateAsync).WithMetadata(new AdminTokenAttribute());
    }

    private static async Task<IResult> EnrollAsync(EnrollRequest request, AccountManagerDb db,
        SpaceKemEnrollment enrollment, ILogger<SpaceKemEnrollment> logger, CancellationToken cancellationToken)
    {
        if (request.Did is { } did)
        {
            if (!await ActiveAccounts(db).AnyAsync(actor => actor.Did == did, cancellationToken))
                return Results.NotFound();

            var result = await ReconcileAsync(did, null, enrollment, logger, cancellationToken);
            return Results.Ok(new { accounts = new[] { result }, cursor = (string?)null });
        }

        var limit = Math.Clamp(request.Limit ?? 10, 1, 25);
        var cursor = request.Cursor ?? "";
        var dids = await ActiveAccounts(db).Where(actor => string.Compare(actor.Did, cursor) > 0)
            .OrderBy(actor => actor.Did).Select(actor => actor.Did).Take(limit + 1).ToArrayAsync(cancellationToken);
        var results = new List<SpaceKemEnrollmentResult>();
        foreach (var accountDid in dids.Take(limit))
        {
            if (results.Count > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            results.Add(await ReconcileAsync(accountDid, null, enrollment, logger, cancellationToken));
        }

        return Results.Ok(new { accounts = results, cursor = dids.Length > limit ? results[^1].Did : null });
    }

    private static async Task<IResult> RotateAsync(RotateRequest request, AccountManagerDb db,
        SpaceKemEnrollment enrollment, ILogger<SpaceKemEnrollment> logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Did) || string.IsNullOrWhiteSpace(request.ExpectedKemKey))
            return Results.BadRequest(new { error = "A DID and its current published KEM key are required." });

        if (!await ActiveAccounts(db).AnyAsync(actor => actor.Did == request.Did, cancellationToken))
            return Results.NotFound();

        return Results.Ok(await ReconcileAsync(request.Did, request.ExpectedKemKey, enrollment, logger, cancellationToken));
    }

    private static IQueryable<Actor> ActiveAccounts(AccountManagerDb db) => db.Actors.AsNoTracking()
        .Where(actor => actor.DeactivatedAt == null && actor.TakedownRef == null && actor.SuspendedAt == null);

    private static async Task<SpaceKemEnrollmentResult> ReconcileAsync(string did, string? rotateFrom,
        SpaceKemEnrollment enrollment, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return await enrollment.ReconcileAsync(did, rotateFrom, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger.LogWarning("KEM enrollment for {Did} failed with {ErrorType}", did, ex.GetType().Name);
            return new(did, "retry", null);
        }
    }

    public sealed record EnrollRequest(string? Cursor, int? Limit, string? Did);
    public sealed record RotateRequest(string Did, string ExpectedKemKey);
}
