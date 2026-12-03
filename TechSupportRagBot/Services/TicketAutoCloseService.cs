using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public class TicketAutoCloseService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TicketAutoCloseService> _logger;

    public TicketAutoCloseService(IServiceScopeFactory scopeFactory, ILogger<TicketAutoCloseService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CloseIdleBotTicketsAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Idle bot ticket auto-close failed.");
            }

            await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken);
        }
    }

    private async Task CloseIdleBotTicketsAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var threshold = DateTime.UtcNow.AddHours(-24);

        var eligible = db.Tickets.Where(x => x.OperatorUserId == null && !x.OperatorAssignments.Any()
            && (x.Status == TicketStatuses.New || x.Status == TicketStatuses.BotAnswered));
        var idle = eligible.Where(x => x.Messages.Any() && !x.Messages.Any(message => message.CreatedAt > threshold));
        var ids = await idle.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(cancellationToken);
        if (ids.Count == 0) return;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Recheck activity after acquiring the same ticket row locks used by message writers.
        await eligible.Where(x => ids.Contains(x.Id))
            .ExecuteUpdateAsync(change => change.SetProperty(x => x.Status, x => x.Status), cancellationToken);
        var closed = await idle.Where(x => ids.Contains(x.Id)).ExecuteUpdateAsync(change => change
            .SetProperty(x => x.Status, TicketStatuses.Closed)
            .SetProperty(x => x.ClosedAt, DateTime.UtcNow), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (closed > 0)
            _logger.LogInformation("Auto-closed {Count} idle bot tickets.", closed);
    }
}
