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
public class LicensesModel(ApplicationDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public bool Archive { get; set; }

    public List<License> Licenses { get; private set; } = [];
    public DateTime Now { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Now = DateTime.UtcNow;
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var clientId = await db.Users.Where(x => x.Id == userId)
            .Select(x => x.ClientId).FirstOrDefaultAsync(cancellationToken);
        if (clientId == null) return;

        var licenses = db.Licenses.AsNoTracking().Where(x => x.ClientId == clientId.Value).Include(x => x.Machine);
        Licenses = await (Archive ? licenses.Archived(Now) : licenses.Current(Now))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync(cancellationToken);
    }
}
