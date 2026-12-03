using BlueNilePds.Core.CommonWeb.Spaces;
using BlueNilePds.Pds.ActorStore.Db;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Pds.ActorStore.Spaces;

public sealed partial class SpaceWriterRepository
{
    public Task<List<SpaceWriterNotification>> GetDueNotificationsAsync(long now, int limit, CancellationToken ct) =>
        _db.SpaceWriterNotifications.AsNoTracking().Where(row => row.NextAttempt <= now)
            .OrderBy(row => row.NextAttempt).ThenBy(row => row.Rev).Take(limit).ToListAsync(ct);

    public async Task FinishNotificationAsync(SpaceWriterNotification notification, long? retryAt, CancellationToken ct)
    {
        var rows = _db.SpaceWriterNotifications.Where(row => row.Space == notification.Space &&
            row.Rev == notification.Rev && row.Attempts == notification.Attempts);
        if (retryAt is { } retry)
            await rows.ExecuteUpdateAsync(set => set.SetProperty(row => row.NextAttempt, retry)
                .SetProperty(row => row.Attempts, row => row.Attempts + 1), ct);
        else
            await rows.ExecuteDeleteAsync(ct);
    }

    public async Task RevokeAsync(SpaceReference space, IReadOnlyList<string> ids, long now, CancellationToken ct)
    {
        var reference = space.ToString();
        var expires = now + 3600;
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await _db.SpaceCredentialRevocations.Where(row => row.Expires <= now).ExecuteDeleteAsync(ct);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO space_credential_revocation (Space, CredentialId, Expires) VALUES ({reference}, {id}, {expires}) ON CONFLICT (Space, CredentialId) DO UPDATE SET Expires = max(Expires, excluded.Expires)", ct);
        await tx.CommitAsync(ct);
    }
}
