using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Client;

[Authorize]
public class ActivateModel : PageModel
{
    private readonly ApplicationDbContext _db;

    public ActivateModel(ApplicationDbContext db) => _db = db;

    [BindProperty]
    public ActivateInput Input { get; set; } = new();

    public string? Message { get; private set; }

    public void OnGet()
    {
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var key = Input.Key.Trim().ToUpperInvariant();

        var now = DateTime.UtcNow;
        var license = await _db.Licenses.AsNoTracking().Current(now)
            .FirstOrDefaultAsync(x => x.Key == key);

        if (license == null)
        {
            ModelState.AddModelError(string.Empty, TechSupportRagBot.Services.UiText.T(HttpContext, "LicenseKeyInvalid"));
            return Page();
        }

        if (license.IsActivated && license.ActivatedByUserId != userId)
        {
            ModelState.AddModelError(string.Empty, TechSupportRagBot.Services.UiText.T(HttpContext, "LicenseAlreadyUsed"));
            return Page();
        }

        var cancellationToken = HttpContext.RequestAborted;
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var linked = await _db.Users.Where(x => x.Id == userId && (x.ClientId == null || x.ClientId == license.ClientId))
            .ExecuteUpdateAsync(change => change.SetProperty(x => x.ClientId, license.ClientId), cancellationToken);
        if (linked == 0)
        {
            ModelState.AddModelError(string.Empty, UiText.T(HttpContext, "LicenseCompanyMismatch"));
            return Page();
        }

        var activated = await _db.Licenses.Current(now).Where(x => x.Id == license.Id && (!x.IsActivated || x.ActivatedByUserId == userId))
            .ExecuteUpdateAsync(change => change.SetProperty(x => x.IsActivated, true)
                .SetProperty(x => x.ActivatedByUserId, userId)
                .SetProperty(x => x.ActivatedAt, now), cancellationToken);
        if (activated == 0)
        {
            ModelState.AddModelError(string.Empty, UiText.T(HttpContext, "LicenseKeyInvalid"));
            return Page();
        }

        await _db.Machines.Where(x => x.Id == license.MachineId)
            .ExecuteUpdateAsync(change => change.SetProperty(x => x.IsLicenseActivated, true)
                .SetProperty(x => x.ActivatedByUserId, userId).SetProperty(x => x.ActivatedAt, now), cancellationToken);

        var hasAccess = await _db.ClientMachines.AnyAsync(x =>
            x.ClientId == license.ClientId &&
            x.MachineId == license.MachineId);

        if (!hasAccess)
        {
            _db.ClientMachines.Add(new Models.ClientMachine
            {
                ClientId = license.ClientId,
                MachineId = license.MachineId
            });
        }

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        Message = TechSupportRagBot.Services.UiText.T(HttpContext, "LicenseActivatedMessage");
        return Page();
    }

    public class ActivateInput
    {
        [Required]
        public string Key { get; set; } = string.Empty;
    }
}
