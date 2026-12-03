using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Admin;

[Authorize]
public class LicensesModel : PageModel
{
    private readonly ApplicationDbContext _db;
    private readonly LicenseMailService _mail;
    private readonly AccessProfileService _access;
    private readonly ILogger<LicensesModel> _logger;

    public LicensesModel(ApplicationDbContext db, LicenseMailService mail, AccessProfileService access, ILogger<LicensesModel> logger)
    {
        _db = db;
        _mail = mail;
        _access = access;
        _logger = logger;
    }

    [BindProperty]
    public LicenseInput Input { get; set; } = new();

    [BindProperty]
    public DateTime? RenewalExpiresAt { get; set; }

    [BindProperty(SupportsGet = true)]
    public bool Archive { get; set; }

    public DateTime Now { get; private set; }

    public List<License> Licenses { get; private set; } = new();
    public SelectList ClientOptions { get; private set; } = new(Array.Empty<object>());
    public SelectList MachineOptions { get; private set; } = new(Array.Empty<object>());

    public async Task OnGetAsync() => await LoadAsync();

    public async Task<IActionResult> OnPostAsync()
    {
        Archive = false;
        if (!ModelState.IsValid)
        {
            await LoadAsync();
            return Page();
        }

        if (!await _db.Clients.AnyAsync(x => x.Id == Input.ClientId)
            || !await _db.Machines.AnyAsync(x => x.Id == Input.MachineId))
        {
            ModelState.AddModelError(string.Empty, UiText.T(HttpContext, "LicenseSelectionInvalid"));
            await LoadAsync();
            return Page();
        }

        var exists = await _db.Licenses.Current(DateTime.UtcNow)
            .AnyAsync(x => x.ClientId == Input.ClientId && x.MachineId == Input.MachineId);

        if (exists)
        {
            ModelState.AddModelError(string.Empty, TechSupportRagBot.Services.UiText.T(HttpContext, "LicenseAlreadyActive"));
            await LoadAsync();
            return Page();
        }

        var license = new License
        {
            ClientId = Input.ClientId,
            MachineId = Input.MachineId,
            Key = LicenseKeyGenerator.Generate(),
            ExpiresAt = Input.ExpiresAt.HasValue
                ? TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Input.ExpiresAt.Value.Date.AddDays(1), DateTimeKind.Unspecified),
                    LicenseLifecycle.Moscow).AddTicks(-1)
                : null
        };

        _db.Licenses.Add(license);
        await _db.SaveChangesAsync();
        return RedirectToPage(new { Archive });
    }

    public async Task<IActionResult> OnPostSendKeyAsync(int id)
    {
        try
        {
            var result = await _mail.SendKeyAsync(id, HttpContext.RequestAborted);
            var key = result switch
            {
                LicenseKeyMailResult.Sent => "LicenseMailSent",
                LicenseKeyMailResult.NoEmail => "LicenseMailNoEmail",
                _ => "LicenseMailUnavailable"
            };
            TempData["LicenseMailStatus"] = UiText.T(HttpContext, key);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not send license key for license {LicenseId}.", id);
            TempData["LicenseMailStatus"] = UiText.T(HttpContext, "LicenseMailFailed");
        }
        return RedirectToPage(new { Archive });
    }

    public async Task<IActionResult> OnPostRenewAsync(int id)
    {
        if (!await _access.IsAllowedAsync(User, "ManageLicenses", HttpContext.RequestAborted))
        {
            return Forbid();
        }

        var license = await _db.Licenses.FindAsync([id], HttpContext.RequestAborted);
        if (license == null || !license.IsActive || !license.ExpiresAt.HasValue)
        {
            TempData["LicenseRenewStatus"] = UiText.T(HttpContext, "LicenseRenewUnavailable");
            return RedirectToPage(new { Archive });
        }

        var now = DateTime.UtcNow;
        var today = LicenseLifecycle.MoscowDate(now);
        var currentEnd = LicenseLifecycle.MoscowDate(license.ExpiresAt.Value);
        if (!RenewalExpiresAt.HasValue || RenewalExpiresAt.Value.Date <= today || RenewalExpiresAt.Value.Date <= currentEnd)
        {
            TempData["LicenseRenewStatus"] = UiText.T(HttpContext, "LicenseRenewInvalidDate");
            return RedirectToPage(new { Archive });
        }

        if (!LicenseLifecycle.IsCurrent(license, now) && await _db.Licenses.Current(now)
                .AnyAsync(x => x.Id != id && x.ClientId == license.ClientId && x.MachineId == license.MachineId,
                    HttpContext.RequestAborted))
        {
            TempData["LicenseRenewStatus"] = UiText.T(HttpContext, "LicenseAlreadyActive");
            return RedirectToPage(new { Archive });
        }

        license.ExpiresAt = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(RenewalExpiresAt.Value.Date.AddDays(1), DateTimeKind.Unspecified), LicenseLifecycle.Moscow).AddTicks(-1);
        await _db.SaveChangesAsync(HttpContext.RequestAborted);
        TempData["LicenseRenewStatus"] = UiText.T(HttpContext, "LicenseRenewed");
        return RedirectToPage();
    }

    public string RenewalMinDate(DateTime expiresAt)
    {
        var today = LicenseLifecycle.MoscowDate(Now);
        var currentEnd = LicenseLifecycle.MoscowDate(expiresAt);
        return (today > currentEnd ? today : currentEnd).AddDays(1).ToString("yyyy-MM-dd");
    }

    public async Task<IActionResult> OnPostDeleteAsync(int id)
    {
        var license = await _db.Licenses.FindAsync(id);
        if (license != null)
        {
            _db.Licenses.Remove(license);
            await _db.SaveChangesAsync();
        }

        return RedirectToPage(new { Archive });
    }

    private async Task LoadAsync()
    {
        Now = DateTime.UtcNow;
        var licenses = _db.Licenses.AsNoTracking().Include(x => x.Client).Include(x => x.Machine);
        Licenses = await (Archive ? licenses.Archived(Now) : licenses.Current(Now))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .ToListAsync(HttpContext.RequestAborted);

        if (Archive) return;
        ClientOptions = new SelectList(await _db.Clients.OrderBy(x => x.Name).ToListAsync(), "Id", "Name");
        MachineOptions = new SelectList(await _db.Machines.OrderBy(x => x.Model).ThenBy(x => x.Name)
            .Select(x => new { x.Id, DisplayName = x.Model + " · " + x.Name + " · " + x.SerialNumber })
            .ToListAsync(), "Id", "DisplayName");
    }

    public class LicenseInput
    {
        [Required]
        public int ClientId { get; set; }

        [Required]
        public int MachineId { get; set; }

        public DateTime? ExpiresAt { get; set; }
    }
}
