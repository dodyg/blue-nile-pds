using BlueNilePds.Pds.AccountManager.Db;
using Microsoft.EntityFrameworkCore;

namespace BlueNilePds.Host.Services;

public sealed class SpaceNotificationWorker(IServiceScopeFactory scopeFactory, ILogger<SpaceNotificationWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        string? cursor = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AccountManagerDb>();
                var actors = db.Actors.AsNoTracking();
                if (cursor is not null)
                    actors = actors.Where(row => string.Compare(row.Did, cursor) > 0);

                const int batchSize = 64;
                var page = await actors.OrderBy(row => row.Did).Select(row => row.Did).Take(batchSize).ToArrayAsync(stoppingToken);
                await Parallel.ForEachAsync(page,
                    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = stoppingToken }, DispatchAsync);
                cursor = page.Length == batchSize ? page[^1] : null;
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("The Spaces notification scan failed. Delivery will retry.");
            }
        }
    }

    private async ValueTask DispatchAsync(string did, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SpaceFederationService>().DispatchAsync(did, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("A Spaces notification batch failed. Delivery will retry.");
        }
    }
}
