using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Client;

[Authorize]
public class TicketModel : PageModel
{
    private readonly ApplicationDbContext _db;
    private readonly TicketWritingService _writing;
    private readonly TicketBotService _bot;
    private readonly TicketClosingService _ticketClosing;
    private readonly ChatTranslationService _translation;
    private readonly RagAuditLogger _auditLogger;
    private readonly ChatMessageDeletionService _messageDeletion;
    private readonly AccessProfileService _access;

    public TicketModel(
        ApplicationDbContext db,
        TicketWritingService writing,
        TicketBotService bot,
        TicketClosingService ticketClosing,
        ChatTranslationService translation,
        RagAuditLogger auditLogger,
        ChatMessageDeletionService messageDeletion,
        AccessProfileService access)
    {
        _db = db;
        _writing = writing;
        _bot = bot;
        _ticketClosing = ticketClosing;
        _translation = translation;
        _auditLogger = auditLogger;
        _messageDeletion = messageDeletion;
        _access = access;
    }

    public Ticket? Ticket { get; private set; }

    public bool HasOlderMessages { get; private set; }

    public List<ChatMessageView> Messages { get; private set; } = new();

    public string? CurrentUserId { get; private set; }

    public bool BotPending { get; private set; }

    public bool CanWriteChat { get; private set; }

    public List<string> ActiveOperatorNames { get; private set; } = new();


    [BindProperty]
    public string? MessageText { get; set; }

    [BindProperty]
    public IFormFile? AttachmentFile { get; set; }

    public async Task<IActionResult> OnGetAsync(int id)
    {
        if (!await LoadAsync(id))
        {
            return NotFound();
        }

        return Page();
    }

    public async Task<IActionResult> OnGetSnapshotAsync(int id, int visibleFromId = 0)
    {
        CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var ticket = await LoadTicketForCurrentClientAsync(id);
        if (ticket == null)
        {
            return new JsonResult(new { ok = false });
        }

        var messageQuery = _db.ChatMessages.Where(x => x.TicketId == id);
        var messageCount = await messageQuery.CountAsync();
        var lastMessageId = await messageQuery
            .OrderByDescending(x => x.Id)
            .Select(x => (int?)x.Id)
            .FirstOrDefaultAsync();
        var activeOperators = await LoadActiveOperatorNamesAsync(id);

        return new JsonResult(new
        {
            ok = true,
            status = ticket.Status,
            statusLabel = UiText.Status(HttpContext, ticket.Status),
            operatorUserId = ticket.OperatorUserId,
            activeOperatorCount = activeOperators.Count,
            activeOperators,
            botPending = await _bot.PendingTickets().AnyAsync(x => x.Id == id, HttpContext.RequestAborted),
            messageCount,
            visibleMessageCount = visibleFromId > 0 ? await messageQuery.CountAsync(x => x.Id >= visibleFromId) : messageCount,
            lastMessageId = lastMessageId ?? 0
        });
    }

    public async Task<IActionResult> OnGetMessagesAsync(int id, int afterId = 0, int? beforeId = null)
    {
        CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (await LoadTicketForCurrentClientAsync(id) == null)
        {
            return NotFound();
        }

        var query = MessageHistory(id);
        var limit = beforeId.HasValue ? ChatMessageFeed.HistoryPageSize : 100;
        var messages = await (beforeId.HasValue
                ? query.Where(x => x.Id < beforeId.Value).OrderByDescending(x => x.Id)
                : query.Where(x => x.Id > afterId).OrderBy(x => x.Id))
            .Take(beforeId.HasValue ? limit + 1 : limit).ToListAsync(HttpContext.RequestAborted);
        var hasOlderMessages = beforeId.HasValue && messages.Count > limit;
        if (beforeId.HasValue)
        {
            if (hasOlderMessages) messages.RemoveAt(limit);
            messages.Reverse();
        }
        var currentUser = await _db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == CurrentUserId);
        return new JsonResult(new
        {
            ok = true,
            hasOlderMessages,
            messages = BuildMessageViews(messages, currentUser).Select(item => ChatMessageFeed.ToPayload(item.Message,
                item.NeedsTranslation, item.Translation, CurrentUserId)).ToList()
        });
    }

    public async Task<IActionResult> OnGetMessageIdsAsync(int id, int fromId = 0)
    {
        CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (await LoadTicketForCurrentClientAsync(id) == null) return NotFound();
        return new JsonResult(new { ok = true, ids = await _db.ChatMessages.AsNoTracking()
            .Where(x => x.TicketId == id && x.Id >= fromId).Select(x => x.Id).ToListAsync() });
    }

    public async Task<IActionResult> OnPostMessageAsync(int id)
    {
        CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        Ticket = await LoadTicketForCurrentClientAsync(id);

        if (Ticket == null)
        {
            return NotFound();
        }

        if (!await _access.IsAllowedAsync(User, "ChatWrite", HttpContext.RequestAborted))
        {
            return IsAjaxRequest()
                ? new JsonResult(new { ok = false, error = UiText.T(HttpContext, "MessageSendForbidden") })
                : Forbid();
        }

        var hasText = !string.IsNullOrWhiteSpace(MessageText);
        var hasAttachment = AttachmentFile is { Length: > 0 };
        ChatMessage? createdMessage = null;
        Attachment? createdAttachment = null;
        var closed = false;

        if ((hasText || hasAttachment) && Ticket!.Status != TicketStatuses.Closed)
        {
            var normalizedMessageText = TextEncodingRepairService.RepairIfNeeded(MessageText).Trim();
            try
            {
                createdMessage = await _writing.SendAsync(id, CurrentUserId!, normalizedMessageText, AttachmentFile,
                    isOperator: false, HttpContext.RequestAborted);
                createdAttachment = createdMessage?.Attachments.SingleOrDefault();
            }
            catch (Exception ex) when (hasAttachment && ex is not OperationCanceledException)
            {
                await LogVideoUploadRejectedAsync(id, ex.Message);
                if (IsAjaxRequest())
                    return new JsonResult(new { ok = false, error = UiText.T(HttpContext, "UploadError") });
                TempData["MessageUploadFailed"] = true;
                return RedirectToPage(new { id });
            }

            if (createdMessage != null && !hasAttachment && BotSimplePhrase.Match(normalizedMessageText) is { } phrase
                && BotSimplePhrase.ClosesTicket(phrase))
            {
                var author = await _db.Users.Where(x => x.Id == CurrentUserId && x.ClientId != null)
                    .Select(x => new { x.Country }).FirstOrDefaultAsync(HttpContext.RequestAborted);
                if (author != null)
                {
                    var locale = ChatTranslationService.NormalizeLanguage(author.Country) == "English" ? "en" : "ru";
                    closed = await _ticketClosing.CloseAsync(Ticket, closingOperatorId: null, new ChatMessage
                    {
                        TicketId = id, AuthorUserId = Ticket.ClientUserId, IsBotMessage = true,
                        Text = BotSimplePhrase.BuildReply(phrase, locale), IsReadByClient = true
                    }, HttpContext.RequestAborted);
                    if (!closed)
                    {
                        await _db.Entry(Ticket).ReloadAsync(HttpContext.RequestAborted);
                        closed = Ticket.Status == TicketStatuses.Closed;
                    }
                }
            }

        }

        if (IsAjaxRequest())
        {
            return new JsonResult(new
            {
                ok = createdMessage != null,
                closed,
                statusLabel = closed ? UiText.Status(HttpContext, TicketStatuses.Closed) : null,
                messageId = createdMessage?.Id,
                text = createdMessage?.Text,
                authorName = UiText.T(HttpContext, "You"),
                createdAt = createdMessage?.CreatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm"),
                lastMessageId = createdMessage?.Id,
                attachment = createdAttachment == null
                    ? null
                    : new
                    {
                        id = createdAttachment.Id,
                        status = createdAttachment.Status,
                        fileName = createdAttachment.OriginalFileName
                    }
            });
        }

        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostDeleteMessageAsync(int id, int messageId)
    {
        CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        Ticket = await LoadTicketForCurrentClientAsync(id);

        if (Ticket == null)
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(CurrentUserId))
        {
            return Forbid();
        }

        if (!await _access.IsAllowedAsync(User, "ChatWrite", HttpContext.RequestAborted))
        {
            return Forbid();
        }

        var deleted = await _messageDeletion.DeleteOwnMessageAsync(id, messageId, CurrentUserId);
        if (IsAjaxRequest()) return new JsonResult(new { ok = deleted });
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnGetAttachmentStatusAsync(int id, int attachmentId)
    {
        CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var ticket = await LoadTicketForCurrentClientAsync(id);
        if (ticket == null)
        {
            return new JsonResult(new { ok = false });
        }

        var attachment = await _db.Attachments
            .Include(x => x.ChatMessage)
            .FirstOrDefaultAsync(x => x.Id == attachmentId && x.ChatMessage != null && x.ChatMessage.TicketId == id);
        if (attachment == null)
        {
            return new JsonResult(new { ok = false });
        }

        return new JsonResult(new
        {
            ok = true,
            attachmentId = attachment.Id,
            messageId = attachment.ChatMessageId,
            status = attachment.Status,
            finalPath = AttachmentUrl(attachment.PublicId),
            previewPath = AttachmentPreviewUrl(attachment.PublicId),
        });
    }

    public IActionResult OnPostBot() => new JsonResult(new { ok = false });

    public async Task<IActionResult> OnPostTranslateAsync(int id, int messageId)
    {
        CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        Ticket = await LoadTicketForCurrentClientAsync(id);

        if (Ticket == null)
        {
            return new JsonResult(new { ok = false });
        }

        var rawMessage = await _db.ChatMessages
            .Include(x => x.AuthorUser)
            .FirstOrDefaultAsync(x => x.Id == messageId && x.TicketId == id);

        var currentUser = await _db.Users.FirstOrDefaultAsync(x => x.Id == CurrentUserId);
        if (rawMessage == null
            || currentUser == null
            || !currentUser.AutoTranslateMessages
            || rawMessage.AuthorUserId == CurrentUserId
            || !_translation.NeedsTranslationByText(rawMessage.Text, rawMessage.AuthorUser?.Country, currentUser.Country))
        {
            return new JsonResult(new { ok = false });
        }

        var targetLanguage = ChatTranslationService.NormalizeLanguage(currentUser.Country);
        var savedTranslation = await _db.ChatMessageTranslations
            .FirstOrDefaultAsync(x => x.ChatMessageId == messageId && x.TargetLanguage == targetLanguage);
        if (savedTranslation != null && savedTranslation.SourceText == rawMessage.Text)
        {
            return new JsonResult(new
            {
                ok = true,
                translation = savedTranslation.Text
            });
        }

        var translation = await _translation.TranslateAsync(rawMessage.Text, rawMessage.AuthorUser?.Country, currentUser.Country);
        if (!string.IsNullOrWhiteSpace(translation))
        {
            if (savedTranslation == null)
            {
                _db.ChatMessageTranslations.Add(new ChatMessageTranslation
                {
                    ChatMessageId = messageId,
                    TargetLanguage = targetLanguage,
                    SourceText = rawMessage.Text,
                    Text = translation
                });
            }
            else
            {
                savedTranslation.SourceText = rawMessage.Text;
                savedTranslation.Text = translation;
                savedTranslation.CreatedAt = DateTime.UtcNow;
            }

            await _db.SaveChangesAsync();
        }

        return new JsonResult(new
        {
            ok = !string.IsNullOrWhiteSpace(translation),
            translation
        });
    }

    private async Task<Ticket?> LoadTicketForCurrentClientAsync(int id)
    {
        var clientId = await GetCurrentClientIdAsync();
        var ticket = await _db.Tickets
            .FirstOrDefaultAsync(x => x.Id == id && clientId != null && _db.Users.Any(user =>
                user.Id == x.ClientUserId && user.ClientId == clientId));

        if (ticket == null && clientId == null
            && await _access.IsAllowedAsync(User, "Tickets", HttpContext.RequestAborted))
        {
            ticket = await _db.Tickets.FirstOrDefaultAsync(x => x.Id == id);
        }

        return ticket;
    }

    private async Task<bool> LoadAsync(int id)
    {
        CurrentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        CanWriteChat = await _access.IsAllowedAsync(User, "ChatWrite", HttpContext.RequestAborted);
        var clientId = await GetCurrentClientIdAsync();

        Ticket = await _db.Tickets
            .Include(x => x.Machine)
            .Include(x => x.OperatorUser)
            .FirstOrDefaultAsync(x => x.Id == id && clientId != null && _db.Users.Any(user =>
                user.Id == x.ClientUserId && user.ClientId == clientId));

        if (Ticket == null && clientId == null
            && await _access.IsAllowedAsync(User, "Tickets", HttpContext.RequestAborted))
        {
            Ticket = await _db.Tickets
                .Include(x => x.Machine)
                .Include(x => x.OperatorUser)
                .FirstOrDefaultAsync(x => x.Id == id);
        }

        if (Ticket == null)
        {
            return false;
        }

        ActiveOperatorNames = await LoadActiveOperatorNamesAsync(id);

        var rawMessages = await MessageHistory(id).OrderByDescending(x => x.Id)
            .Take(ChatMessageFeed.HistoryPageSize + 1).ToListAsync(HttpContext.RequestAborted);
        HasOlderMessages = rawMessages.Count > ChatMessageFeed.HistoryPageSize;
        if (HasOlderMessages) rawMessages.RemoveAt(ChatMessageFeed.HistoryPageSize);
        rawMessages.Reverse();

        var currentUser = await _db.Users.FirstOrDefaultAsync(x => x.Id == CurrentUserId);
        Messages = BuildMessageViews(rawMessages, currentUser);

        if (rawMessages.Count > 0)
        {
            var lastId = rawMessages[^1].Id;
            await _db.ChatMessages.Where(x => x.TicketId == id && x.Id <= lastId
                    && x.AuthorUserId != CurrentUserId && !x.IsReadByClient)
                .ExecuteUpdateAsync(change => change.SetProperty(x => x.IsReadByClient, true), HttpContext.RequestAborted);
        }

        BotPending = await _bot.PendingTickets().AnyAsync(x => x.Id == id, HttpContext.RequestAborted);
        return true;
    }

    private async Task<List<string>> LoadActiveOperatorNamesAsync(int ticketId)
    {
        var activeSince = OperatorTimeTrackingService.ActiveSinceUtc;
        var names = await _db.OperatorChatPresences
            .AsNoTracking()
            .Include(x => x.OperatorUser)
            .Where(x => x.TicketId == ticketId && x.LastActivityAt >= activeSince)
            .OrderBy(x => x.OperatorUser!.FullName ?? x.OperatorUser.UserName)
            .Select(x => x.OperatorUser == null
                ? string.Empty
                : x.OperatorUser.FullName ?? x.OperatorUser.UserName ?? string.Empty)
            .ToListAsync();
        return names.Select(name => string.IsNullOrWhiteSpace(name) ? UiText.T(HttpContext, "Operator") : name)
            .Distinct()
            .ToList();
    }

    private IQueryable<ChatMessage> MessageHistory(int id) => _db.ChatMessages.AsNoTracking()
        .Where(x => x.TicketId == id).Include(x => x.AuthorUser).Include(x => x.Attachments)
        .Include(x => x.Translations).AsSplitQuery();

    private List<ChatMessageView> BuildMessageViews(List<ChatMessage> messages, ApplicationUser? currentUser)
    {
        var result = new List<ChatMessageView>();
        foreach (var message in messages)
        {
            var viewerCountry = currentUser?.Country;
            var targetLanguage = currentUser?.AutoTranslateMessages == true
                ? ChatTranslationService.NormalizeLanguage(viewerCountry)
                : null;
            var needsTranslation = targetLanguage != null
                && message.AuthorUserId != CurrentUserId
                && _translation.NeedsTranslationByText(message.Text, message.AuthorUser?.Country, viewerCountry);
            var translation = needsTranslation
                ? message.Translations.FirstOrDefault(x => x.TargetLanguage == targetLanguage && x.SourceText == message.Text)?.Text
                : null;

            result.Add(new ChatMessageView(message, needsTranslation, translation));
        }

        return result;
    }

    private Task<int?> GetCurrentClientIdAsync()
    {
        return _db.Users
            .Where(x => x.Id == CurrentUserId)
            .Select(x => x.ClientId)
            .FirstOrDefaultAsync();
    }

    private bool IsAjaxRequest()
    {
        return string.Equals(Request.Headers.XRequestedWith, "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);
    }

    private static string AttachmentUrl(Guid publicId) => $"/attachments/{publicId:D}";

    private static string AttachmentPreviewUrl(Guid publicId) => $"/attachments/{publicId:D}/preview";

    private Task LogVideoUploadRejectedAsync(int ticketId, string reason)
    {
        return _auditLogger.WriteAsync("VideoUploadRejected", new
        {
            ticketId,
            fileName = AttachmentFile?.FileName,
            contentType = AttachmentFile?.ContentType,
            sizeBytes = AttachmentFile?.Length,
            reason
        }, HttpContext.TraceIdentifier);
    }

    public sealed record ChatMessageView(ChatMessage Message, bool NeedsTranslation, string? Translation);
}

