namespace TechSupportRagBot.Services;

public sealed class EmbeddingIndexBackgroundService(IServiceScopeFactory scopes, ILogger<EmbeddingIndexBackgroundService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var settings = scope.ServiceProvider.GetRequiredService<SystemSettingsService>();
                var pending = await settings.GetEmbeddingIndexRequestAsync(stoppingToken);
                if (pending is { Failed: false })
                {
                    var ingestion = scope.ServiceProvider.GetRequiredService<KnowledgeIngestionService>();
                    if (!await ingestion.BuildEmbeddingIndexAsync(pending.Provider, pending.Model, stoppingToken, pending))
                        await settings.CompleteEmbeddingIndexRequestAsync(pending, success: false, stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not process the requested embedding index.");
            }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }
}
