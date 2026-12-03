using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Client;

[Authorize]
public class NewTicketModel : PageModel
{
    private readonly ApplicationDbContext _db;

    public NewTicketModel(ApplicationDbContext db) => _db = db;

    [BindProperty]
    public TicketInput Input { get; set; } = new();

    public bool HasEligibleMachines { get; private set; }

    public SelectList MachineOptions { get; private set; } = new(Array.Empty<object>());

    public async Task OnGetAsync() => await LoadAsync();

    public async Task<IActionResult> OnPostAsync()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        if (!ModelState.IsValid)
        {
            await LoadAsync();
            return Page();
        }

        var cancellationToken = HttpContext.RequestAborted;
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        // Serialize creation with revocation of the company's last matching license.
        var licensed = await EligibleLicenses(userId).Where(x => x.MachineId == Input.MachineId)
            .ExecuteUpdateAsync(change => change.SetProperty(x => x.IsActive, x => x.IsActive), cancellationToken);
        if (licensed == 0)
        {
            ModelState.AddModelError(string.Empty, UiText.T(HttpContext, "TicketLicenseRequired"));
            await LoadAsync();
            return Page();
        }

        var ticket = new Ticket
        {
            Title = TextEncodingRepairService.RepairIfNeeded(Input.Title).Trim(),
            MachineId = Input.MachineId,
            ClientUserId = userId,
            Status = TicketStatuses.New
        };

        ticket.Messages.Add(new ChatMessage
        {
            AuthorUserId = userId,
            Text = TextEncodingRepairService.RepairIfNeeded(Input.Question).Trim(),
            IsReadByClient = true
        });
        _db.Tickets.Add(ticket);
        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return RedirectToPage("/Client/Ticket", new { id = ticket.Id });
    }

    private async Task LoadAsync()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var machines = await EligibleMachines(userId).OrderBy(x => x.Name).ToListAsync(HttpContext.RequestAborted);
        HasEligibleMachines = machines.Count > 0;

        MachineOptions = new SelectList(
            machines.Select(x => new
            {
                x.Id,
                DisplayName = string.Join(" · ", new[]
                {
                    x.Name,
                    string.IsNullOrWhiteSpace(x.Model) ? null : x.Model,
                    string.IsNullOrWhiteSpace(x.SerialNumber) ? null : $"SN: {x.SerialNumber}"
                }.Where(part => !string.IsNullOrWhiteSpace(part)))
            }),
            "Id",
            "DisplayName");
    }

    private IQueryable<Machine> EligibleMachines(string? userId) =>
        EligibleLicenses(userId).Select(license => license.Machine!).Distinct();

    private IQueryable<License> EligibleLicenses(string? userId)
    {
        var now = DateTime.UtcNow;
        return _db.Licenses.AsNoTracking().Current(now).Where(license => license.IsActivated
            && _db.Users.Any(user => user.Id == userId && user.ClientId == license.ClientId)
            && _db.ClientMachines.Any(link => link.ClientId == license.ClientId && link.MachineId == license.MachineId));
    }

    public class TicketInput
    {
        [Required]
        public int MachineId { get; set; }

        [Required]
        public string Title { get; set; } = string.Empty;

        [Required]
        public string Question { get; set; } = string.Empty;
    }
}
