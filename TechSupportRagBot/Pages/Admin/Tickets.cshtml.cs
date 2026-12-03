using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Admin;

[Authorize]
public class TicketsModel : PageModel
{
    private readonly ApplicationDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly TicketDeletionService _ticketDeletion;
    private readonly AccessProfileService _access;
    private readonly ChatTicketAccessService _ticketAccess;
    private readonly TicketWritingService _writing;

    public TicketsModel(
        ApplicationDbContext db,
        UserManager<ApplicationUser> userManager,
        TicketDeletionService ticketDeletion,
        AccessProfileService access,
        ChatTicketAccessService ticketAccess,
        TicketWritingService writing)
    {
        _db = db;
        _userManager = userManager;
        _ticketDeletion = ticketDeletion;
        _access = access;
        _ticketAccess = ticketAccess;
        _writing = writing;
    }

    [BindProperty]
    public string? OperatorId { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? StatusFilter { get; set; }

    private const int PageSize = 50;

    [BindProperty(SupportsGet = true)]
    public string? ClientKey { get; set; }
    [BindProperty(SupportsGet = true)]
    public int? MachineId { get; set; }
    [BindProperty(SupportsGet = true)]
    public int TicketPage { get; set; } = 1;

    public ClientTicketGroup? SelectedClient { get; private set; }
    public List<MachineOption> Machines { get; private set; } = new();
    public List<MachineTicketGroup> VisibleMachines { get; private set; } = new();
    public int PageCount { get; private set; }
    public int TotalTicketCount { get; private set; }

    public Dictionary<string, string> TicketRoute(int? page = null) => new()
    {
        ["clientKey"] = ClientKey ?? "",
        ["statusFilter"] = StatusFilter ?? "",
        ["machineId"] = MachineId?.ToString() ?? "",
        ["ticketPage"] = (page ?? TicketPage).ToString()
    };
    public List<ClientTicketGroup> ClientGroups { get; private set; } = new();
    public int TotalUnreadCount { get; private set; }

    public List<OperatorOption> OperatorOptions { get; private set; } = new();
    public bool CanAssignOperatorsToTickets { get; private set; }
    public bool CanDeleteTickets { get; private set; }

    public async Task OnGetAsync() => await LoadAsync();

    public async Task<IActionResult> OnPostAddOperatorAsync(int id)
    {
        if (!await _ticketAccess.CanReadAsync(User, id, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        if (!await _access.IsAllowedAsync(User, "AssignOperatorsToTickets", HttpContext.RequestAborted))
        {
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(OperatorId))
        {
            return RedirectToPage(TicketRoute());
        }

        await _writing.AssignAsync(id, OperatorId, takeToWork: false, HttpContext.RequestAborted);

        return RedirectToPage(TicketRoute());
    }

    public async Task<IActionResult> OnPostRemoveOperatorAsync(int id, string operatorId)
    {
        if (!await _ticketAccess.CanReadAsync(User, id, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        if (!await _access.IsAllowedAsync(User, "AssignOperatorsToTickets", HttpContext.RequestAborted))
        {
            return Forbid();
        }

        var assignment = await _db.TicketOperatorAssignments
            .FirstOrDefaultAsync(x => x.TicketId == id && x.OperatorUserId == operatorId);

        if (assignment != null)
        {
            _db.TicketOperatorAssignments.Remove(assignment);
            await _db.SaveChangesAsync();
        }

        return RedirectToPage(TicketRoute());
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id)
    {
        if (!await _ticketAccess.CanReadAsync(User, id, HttpContext.RequestAborted))
        {
            return NotFound();
        }

        if (!await _access.IsAllowedAsync(User, "DeleteTickets", HttpContext.RequestAborted))
        {
            return Forbid();
        }

        await _ticketDeletion.DeleteTicketAsync(id);
        return RedirectToPage(TicketRoute());
    }

    private async Task LoadAsync()
    {
        CanAssignOperatorsToTickets = await _access.IsAllowedAsync(User, "AssignOperatorsToTickets", HttpContext.RequestAborted);
        CanDeleteTickets = await _access.IsAllowedAsync(User, "DeleteTickets", HttpContext.RequestAborted);

        var cancellationToken = HttpContext.RequestAborted;
        var ticketsQuery = await _ticketAccess.ScopeTicketsAsync(User, _db.Tickets.AsNoTracking(), cancellationToken);
        if (!string.IsNullOrWhiteSpace(StatusFilter))
        {
            ticketsQuery = ticketsQuery.Where(x => x.Status == StatusFilter);
        }

        var currentUserId = _userManager.GetUserId(User);
        var defaultClientName = UiText.T(HttpContext, "Client");
        var grouped = await ticketsQuery
            .Select(ticket => new
            {
                ClientId = ticket.ClientUser!.ClientId,
                Name = ticket.ClientUser!.Client!.Name ?? ticket.ClientUser.FullName ?? ticket.ClientUser.UserName ?? defaultClientName,
                Unread = ticket.Messages.Count(message => currentUserId != null && message.AuthorUserId != currentUserId
                    && !message.IsBotMessage && !message.OperatorReads.Any(read => read.OperatorUserId == currentUserId))
            })
            .GroupBy(x => new { x.ClientId, x.Name })
            .Select(group => new { group.Key.ClientId, group.Key.Name, Count = group.Count(), Unread = group.Sum(x => x.Unread) })
            .OrderBy(x => x.Name).ThenBy(x => x.ClientId)
            .ToListAsync(cancellationToken);

        ClientGroups = grouped.Select(x => new ClientTicketGroup(x.ClientId?.ToString() ?? "user:" + x.Name,
            x.ClientId, x.Name, x.Count, x.Unread)).ToList();
        TotalTicketCount = ClientGroups.Sum(x => x.TicketCount);
        TotalUnreadCount = ClientGroups.Sum(x => x.UnreadCount);
        SelectedClient = ClientGroups.Find(x => x.Key == ClientKey) ?? ClientGroups.FirstOrDefault();
        if (SelectedClient is not { } selected)
        {
            return;
        }

        ClientKey = selected.Key;
        var clientTickets = selected.ClientId is { } clientId
            ? ticketsQuery.Where(x => x.ClientUser!.ClientId == clientId)
            : ticketsQuery.Where(x => x.ClientUser!.ClientId == null
                && (x.ClientUser.FullName ?? x.ClientUser.UserName ?? defaultClientName) == selected.ClientName);

        var defaultMachineName = UiText.T(HttpContext, "Machine");
        var machines = await clientTickets
            .Select(x => new { Id = x.MachineId, Name = x.Machine!.Name ?? defaultMachineName, x.Machine.SerialNumber })
            .Distinct().OrderBy(x => x.Name).ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        Machines = machines.Select(x => new MachineOption(x.Id, x.Name, x.SerialNumber)).ToList();
        if (MachineId is { } machineId && Machines.Exists(x => x.Id == machineId))
        {
            clientTickets = clientTickets.Where(x => x.MachineId == machineId);
        }
        else
        {
            MachineId = null;
        }

        var count = MachineId.HasValue ? await clientTickets.CountAsync(cancellationToken) : selected.TicketCount;
        PageCount = Math.Max(1, (count + PageSize - 1) / PageSize);
        TicketPage = Math.Clamp(TicketPage, 1, PageCount);
        var rows = await clientTickets.AsSplitQuery()
            .Include(x => x.Machine)
            .Include(x => x.ClientUser)
            .Include(x => x.ResolvedAnswers)
            .Include(x => x.OperatorAssignments).ThenInclude(x => x.OperatorUser)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Skip((TicketPage - 1) * PageSize).Take(PageSize)
            .Select(ticket => new TicketRow(ticket, ticket.Messages.Count(message => currentUserId != null
                && message.AuthorUserId != currentUserId && !message.IsBotMessage
                && !message.OperatorReads.Any(read => read.OperatorUserId == currentUserId))))
            .ToListAsync(cancellationToken);
        VisibleMachines = rows.GroupBy(x => new { x.Ticket.MachineId, Name = x.Ticket.Machine?.Name ?? defaultMachineName })
            .OrderBy(x => x.Key.Name)
            .Select(x => new MachineTicketGroup(x.Key.Name, x.ToList()))
            .ToList();

        if (!CanAssignOperatorsToTickets)
        {
            return;
        }

        var roleOperators = await _userManager.GetUsersInRoleAsync("Operator");
        var profileOperators = await _db.Users
            .Where(x => x.AccessProfile == AccessProfileService.Operator)
            .ToListAsync();

        OperatorOptions = roleOperators
            .Concat(profileOperators)
            .GroupBy(x => x.Id)
            .Select(x => x.First())
            .OrderBy(x => x.FullName ?? x.UserName)
            .Select(x => new OperatorOption(x.Id, x.FullName ?? x.UserName ?? x.Id))
            .ToList();
    }

    public sealed record OperatorOption(string Id, string Name);
    public sealed record TicketRow(Ticket Ticket, int UnreadCount);
    public sealed record MachineOption(int Id, string Name, string? SerialNumber);
    public sealed record MachineTicketGroup(string MachineName, List<TicketRow> Rows);
    public sealed record ClientTicketGroup(string Key, int? ClientId, string ClientName, int TicketCount, int UnreadCount);
}
