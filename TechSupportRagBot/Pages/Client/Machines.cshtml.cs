using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Pages.Client;

[Authorize]
public class MachinesModel : PageModel
{
    private readonly ApplicationDbContext _db;

    public MachinesModel(ApplicationDbContext db) => _db = db;

    public List<TechSupportRagBot.Models.ClientMachine> Machines { get; private set; } = new();

    public IReadOnlyDictionary<int, License> LicensesByMachine { get; private set; } = new Dictionary<int, License>();
    public DateTime Now { get; private set; }

    public async Task OnGetAsync()
    {
        Now = DateTime.UtcNow;
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var clientId = await _db.Users.Where(x => x.Id == userId).Select(x => x.ClientId).FirstOrDefaultAsync();

        Machines = clientId == null
            ? new List<TechSupportRagBot.Models.ClientMachine>()
            : await _db.ClientMachines
                .Include(x => x.Machine)
                .Where(x => x.ClientId == clientId)
                .OrderBy(x => x.Machine!.Name)
                .ToListAsync(HttpContext.RequestAborted);

        if (clientId != null)
        {
            var licenses = await _db.Licenses.AsNoTracking().Where(x => x.ClientId == clientId)
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).ToListAsync(HttpContext.RequestAborted);
            LicensesByMachine = licenses.GroupBy(x => x.MachineId).ToDictionary(group => group.Key,
                group => group.OrderByDescending(x => LicenseLifecycle.IsCurrent(x, Now))
                    .ThenByDescending(x => x.IsActivated).First());
        }
    }
}
