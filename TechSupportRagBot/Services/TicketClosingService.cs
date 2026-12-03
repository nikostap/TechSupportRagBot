using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public sealed class TicketClosingService(ApplicationDbContext db, ResolvedTicketKnowledgeService knowledge)
{
    public async Task<bool> CloseAsync(Ticket ticket, string? closingOperatorId, ChatMessage? confirmation,
        CancellationToken cancellationToken, int? expectedQuestionId = null)
    {
        if (ticket.Status == TicketStatuses.Closed) return false;

        await db.Entry(ticket).Reference(x => x.ClientUser).LoadAsync(cancellationToken);
        var messages = await db.ChatMessages.AsNoTracking().Include(x => x.AuthorUser)
            .Where(x => x.TicketId == ticket.Id && !string.IsNullOrWhiteSpace(x.Text))
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var shouldBuildDrafts = closingOperatorId != null || messages.Any(message => !message.IsBotMessage
            && message.AuthorUser != null && !ResolvedTicketKnowledgeService.IsClientMessage(ticket, message));
        var drafts = shouldBuildDrafts ? await knowledge.BuildManyAsync(ticket, messages, cancellationToken) : [];

        // Commit the status and its related records once, even if both sides try to close the chat.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var closedAt = DateTime.UtcNow;
        var query = db.Tickets.Where(x => x.Id == ticket.Id && x.Status != TicketStatuses.Closed);
        if (expectedQuestionId.HasValue)
            query = query.Where(x => x.OperatorUserId == null && !x.OperatorAssignments.Any()
                && (x.Status == TicketStatuses.New || x.Status == TicketStatuses.BotAnswered));
        var changed = await query
            .ExecuteUpdateAsync(change => change
                .SetProperty(x => x.Status, TicketStatuses.Closed)
                .SetProperty(x => x.ClosedAt, closedAt)
                .SetProperty(x => x.OperatorUserId, x => x.OperatorUserId ?? closingOperatorId), cancellationToken);
        if (changed == 0) return false;
        if (expectedQuestionId.HasValue && (!await db.ChatMessages.AnyAsync(x => x.Id == expectedQuestionId
                && x.TicketId == ticket.Id, cancellationToken)
            || await db.ChatMessages.AnyAsync(x => x.TicketId == ticket.Id && x.Id > expectedQuestionId
                && x.Text != "", cancellationToken))) return false;

        if (confirmation != null) db.ChatMessages.Add(confirmation);
        foreach (var item in drafts)
            db.ResolvedAnswers.Add(new ResolvedAnswer
            {
                TicketId = ticket.Id,
                MachineId = ticket.MachineId,
                Title = item.Title ?? ticket.Title,
                Question = item.Question,
                Answer = item.Answer,
                AlternativeQuestions = item.AlternativeQuestions,
                Tags = item.Tags,
                NodeName = item.NodeName,
                ProblemType = item.ProblemType,
                Confidence = item.Confidence,
                Status = ResolvedAnswerStatuses.Draft,
                Category = string.IsNullOrWhiteSpace(item.Category) ? "Решённые обращения" : item.Category
            });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
