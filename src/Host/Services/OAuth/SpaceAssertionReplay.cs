using BlueNilePds.Pds.AccountManager.Db;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Host.Services.OAuth;

internal static class SpaceAssertionReplay
{
    public static async Task<bool> TryConsumeAsync(AccountManagerDb db, string issuer, string id, long expires,
        TimeProvider clock, CancellationToken ct)
    {
        var expiredBefore = clock.GetUtcNow().ToUnixTimeSeconds() - 5;
        if (expires <= expiredBefore)
            return false;

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM space_attestation_replay WHERE Expires <= {expiredBefore}", ct);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO space_attestation_replay (ClientId, TokenId, Expires) VALUES ({issuer}, {id}, {expires}) ON CONFLICT (ClientId, TokenId) DO NOTHING",
            ct);
        return inserted == 1;
    }
}
