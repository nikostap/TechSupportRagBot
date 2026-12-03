using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public sealed class QaIndexRetryBackgroundService(IServiceScopeFactory scopes, ILogger<QaIndexRetryBackgroundService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cursor = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var retryBefore = DateTime.UtcNow.AddMinutes(-1);
                var ids = await db.QAEntries.AsNoTracking()
                    .Where(x => x.Id > cursor && x.Status == QAEntryStatuses.Verified && x.UpdatedAt < retryBefore
                        && !x.Chunks.Any(chunk => chunk.QdrantPointId != null && chunk.QdrantPointId != ""))
                    .OrderBy(x => x.Id).Select(x => x.Id).Take(25).ToListAsync(stoppingToken);
                cursor = ids.Count == 25 ? ids[^1] : 0;
                foreach (var id in ids)
                {
                    await using var entryScope = scopes.CreateAsyncScope();
                    try
                    {
                        var qa = entryScope.ServiceProvider.GetRequiredService<QAService>();
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        timeout.CancelAfter(TimeSpan.FromSeconds(20));
                        await qa.RetryVectorAsync(id, timeout.Token);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Could not retry the vector for QA {QaId}.", id);
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not load QA entries awaiting a vector.");
            }
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }
}
