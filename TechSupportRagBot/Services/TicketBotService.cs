using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public sealed class TicketBotService(
    ApplicationDbContext db, SupportBotService bot, TicketClosingService closing)
{
    private IQueryable<Ticket> EligibleTickets => db.Tickets.Where(ticket =>
        (ticket.Status == TicketStatuses.New || ticket.Status == TicketStatuses.BotAnswered)
        && ticket.OperatorUserId == null && !ticket.OperatorAssignments.Any());

    public IQueryable<Ticket> PendingTickets() => EligibleTickets.Where(ticket => ticket.Messages.Any(question =>
        !question.IsBotMessage && question.Text != ""
        && (question.AuthorUserId == ticket.ClientUserId ||
            (ticket.ClientUser!.ClientId != null && question.AuthorUser!.ClientId == ticket.ClientUser.ClientId))
        && !ticket.Messages.Any(answer => answer.IsBotMessage && answer.Id > question.Id)));

    public async Task AnswerAsync(int ticketId, CancellationToken cancellationToken)
    {
        var ticket = await EligibleTickets.Include(x => x.ClientUser)
            .SingleOrDefaultAsync(x => x.Id == ticketId, cancellationToken);
        if (ticket == null) return;

        var companyId = ticket.ClientUser?.ClientId;
        var messages = db.ChatMessages.AsNoTracking().Where(message => message.TicketId == ticketId
            && (message.IsBotMessage || message.AuthorUserId == ticket.ClientUserId ||
                (companyId != null && message.AuthorUser!.ClientId == companyId)) && message.Text != "");
        var question = await messages.OrderByDescending(x => x.Id)
            .Select(x => new { x.Id, x.Text, x.IsBotMessage, x.AuthorUser!.Country })
            .FirstOrDefaultAsync(cancellationToken);
        if (question == null || question.IsBotMessage) return;

        var history = await messages.Where(x => x.Id < question.Id)
            .OrderByDescending(x => x.Id).Take(12)
            .Select(x => new BotChatTurn(x.IsBotMessage, x.Text)).ToListAsync(cancellationToken);
        history.Reverse();

        var result = await bot.AnswerAsync(question.Text, ticket.MachineId, question.Country,
            cancellationToken, priorTurns: history);
        var response = new ChatMessage
        {
            TicketId = ticketId, AuthorUserId = ticket.ClientUserId, IsBotMessage = true,
            Text = result.Text, IsReadByClient = true
        };
        if (result.ShouldCloseTicket)
        {
            await closing.CloseAsync(ticket, closingOperatorId: null, response, cancellationToken,
                expectedQuestionId: question.Id);
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The row lock serializes bot replies with incoming messages, operator assignment and closure.
        var state = result.ShouldEscalate ? TicketStatuses.WaitingForOperator : TicketStatuses.BotAnswered;
        var updated = await EligibleTickets.Where(x => x.Id == ticketId)
            .ExecuteUpdateAsync(change => change.SetProperty(x => x.Status, state), cancellationToken);
        if (updated == 0 || !await messages.AnyAsync(x => x.Id == question.Id, cancellationToken)
            || await messages.AnyAsync(x => x.Id > question.Id, cancellationToken))
            return;

        foreach (var media in result.Media)
            response.Attachments.Add(new Attachment
            {
                PublicId = Guid.NewGuid(), OriginalFileName = media.OriginalFileName, StoredFileName = media.StoredFileName,
                FilePath = media.FilePath, StorageProvider = media.StorageProvider, OwnsStoredFile = false,
                ContentType = media.ContentType, SizeBytes = media.SizeBytes, OriginalSize = media.SizeBytes,
                Status = AttachmentStatuses.Ready
            });
        db.ChatMessages.Add(response);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}

public sealed class TicketBotBackgroundService(IServiceScopeFactory scopes, ILogger<TicketBotBackgroundService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var ids = await scope.ServiceProvider.GetRequiredService<TicketBotService>().PendingTickets()
                    .OrderBy(x => x.CreatedAt).Select(x => x.Id).Take(8).ToListAsync(stoppingToken);
                await Parallel.ForEachAsync(ids, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 2, CancellationToken = stoppingToken
                }, async (id, token) =>
                {
                    try
                    {
                        await using var ticketScope = scopes.CreateAsyncScope();
                        await ticketScope.ServiceProvider.GetRequiredService<TicketBotService>().AnswerAsync(id, token);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        logger.LogError(ex, "Could not process pending bot ticket {TicketId}.", id);
                    }
                });
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Could not load pending bot tickets.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
