using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public sealed class TicketWritingService(
    ApplicationDbContext db, FileStorageService storage, FileUploadValidationService uploads,
    IBackgroundTaskQueue videoQueue, ILogger<TicketWritingService> logger)
{
    public async Task<ChatMessage?> SendAsync(int ticketId, string userId, string text, IFormFile? file,
        bool isOperator, CancellationToken cancellationToken)
    {
        var message = new ChatMessage
        {
            TicketId = ticketId, AuthorUserId = userId, Text = text,
            IsReadByClient = !isOperator, IsReadByOperator = isOperator
        };
        Attachment? attachment = null;
        string? storedKey = null;
        var committed = false;
        try
        {
            if (file is { Length: > 0 })
            {
                await using var upload = await uploads.ValidateAsync(file, UploadPurpose.Chat, cancellationToken);
                var video = upload.Kind == UploadKind.Video;
                var provider = await storage.GetSelectedProviderAsync(cancellationToken);
                var publicId = Guid.NewGuid();
                var storedName = video ? $"{publicId:N}.source{upload.Extension}" : $"{publicId:N}{upload.Extension}";
                storedKey = video ? $"temp/{ticketId}/{storedName}" : $"chat/{ticketId}/{storedName}";
                attachment = new Attachment
                {
                    PublicId = publicId, OriginalFileName = upload.OriginalFileName, StoredFileName = storedName,
                    FilePath = video ? string.Empty : storedKey, StorageProvider = provider,
                    TempFilePath = video ? storedKey : null, TempStorageProvider = video ? provider : null,
                    ContentType = upload.ContentType, SizeBytes = upload.Length, OriginalSize = upload.Length,
                    Status = video ? AttachmentStatuses.Processing : AttachmentStatuses.Ready
                };
                await storage.SaveAsync(provider, storedKey, upload.Content, upload.ContentType, cancellationToken);
                message.Attachments.Add(attachment);
            }

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var open = OpenTicket(ticketId);
            var updated = isOperator
                ? await open.ExecuteUpdateAsync(change => change
                    .SetProperty(x => x.Status, TicketStatuses.InProgress)
                    .SetProperty(x => x.OperatorUserId, x => x.OperatorUserId ?? userId), cancellationToken)
                : await open.ExecuteUpdateAsync(change => change.SetProperty(x => x.Status, x =>
                    x.OperatorUserId == null && x.Status != TicketStatuses.WaitingForOperator
                        ? TicketStatuses.New : x.Status), cancellationToken);
            if (updated == 0) return null;

            if (isOperator) await AddAssignmentAsync(ticketId, userId, cancellationToken);
            db.ChatMessages.Add(message);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(CancellationToken.None);
            committed = true;
        }
        finally
        {
            if (!committed && storedKey != null && attachment != null)
            {
                try { await storage.DeleteAsync(attachment.StorageProvider, storedKey, CancellationToken.None); }
                catch (Exception ex) { logger.LogWarning(ex, "Could not clean up a rejected attachment for ticket {TicketId}.", ticketId); }
            }
        }

        if (attachment?.Status == AttachmentStatuses.Processing)
            videoQueue.TryQueue(new VideoProcessingTask(attachment.Id));
        return message;
    }

    public async Task AssignAsync(int ticketId, string operatorId, bool takeToWork, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var updated = takeToWork
            ? await OpenTicket(ticketId).ExecuteUpdateAsync(change => change
                .SetProperty(x => x.OperatorUserId, operatorId)
                .SetProperty(x => x.Status, TicketStatuses.InProgress), cancellationToken)
            : await OpenTicket(ticketId).ExecuteUpdateAsync(change => change.SetProperty(x => x.Status, x => x.Status),
                cancellationToken);
        if (updated == 0) return;
        if (await AddAssignmentAsync(ticketId, operatorId, cancellationToken))
        {
            if (!takeToWork)
                await OpenTicket(ticketId).ExecuteUpdateAsync(
                    change => change.SetProperty(x => x.Status, TicketStatuses.WaitingForOperator), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private IQueryable<Ticket> OpenTicket(int ticketId) =>
        db.Tickets.Where(x => x.Id == ticketId && x.Status != TicketStatuses.Closed);

    private async Task<bool> AddAssignmentAsync(int ticketId, string operatorId, CancellationToken cancellationToken)
    {
        if (await db.TicketOperatorAssignments.AnyAsync(
                x => x.TicketId == ticketId && x.OperatorUserId == operatorId, cancellationToken)) return false;
        db.TicketOperatorAssignments.Add(new TicketOperatorAssignment { TicketId = ticketId, OperatorUserId = operatorId });
        return true;
    }
}
