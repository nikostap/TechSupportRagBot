using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Operator;

[Authorize]
public class IndexModel : PageModel
{
    private readonly ApplicationDbContext _db;
    private readonly AccessProfileService _access;

    public IndexModel(ApplicationDbContext db, AccessProfileService access)
    {
        _db = db;
        _access = access;
    }

    public bool CanViewWaitingTickets { get; private set; }

    public List<TicketGroup> TicketGroups { get; private set; } = new();

    public async Task OnGetAsync()
    {
        CanViewWaitingTickets = await _access.IsAllowedAsync(User, "Tickets", HttpContext.RequestAborted);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        var tickets = await _db.Tickets.AsNoTracking().Include(x => x.Machine).Include(x => x.ClientUser)
            .Where(x => x.Status != TicketStatuses.Closed && (x.OperatorUserId == userId
                || x.OperatorAssignments.Any(a => a.OperatorUserId == userId)))
            .OrderByDescending(x => x.CreatedAt)
            .Select(ticket => new TicketRow(ticket, ticket.Status == TicketStatuses.WaitingForOperator
                    && !ticket.Messages.Any(x => x.AuthorUserId == userId && !x.IsBotMessage),
                string.IsNullOrWhiteSpace(userId) ? 0 : ticket.Messages.Count(x => x.AuthorUserId != userId
                    && !x.OperatorReads.Any(read => read.OperatorUserId == userId))))
            .ToListAsync(HttpContext.RequestAborted);

        TicketGroups = tickets
            .GroupBy(x => new
            {
                MachineId = x.Ticket.MachineId,
                Name = x.Ticket.Machine?.Name ?? "Machine"
            })
            .OrderBy(x => x.Key.Name)
            .Select(x => new TicketGroup(x.Key.Name, x.OrderByDescending(r => r.UnreadCount > 0).ThenByDescending(r => r.Ticket.CreatedAt).ToList()))
            .ToList();
    }

    public sealed record TicketRow(Ticket Ticket, bool IsNewAssigned, int UnreadCount);
    public sealed record TicketGroup(string MachineName, List<TicketRow> Rows);
}
