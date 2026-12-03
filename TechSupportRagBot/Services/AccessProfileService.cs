using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public class AccessProfileService
{
    public const string Manager = "Manager";
    public const string Engineer = "Engineer";
    public const string Operator = "Operator";
    public const string Programmer = "Programmer";
    public const string Administrator = "Administrator";
    public const string Observer = "Observer";
    public const string Client = "Client";
    public const string ClientOperator = "ClientOperator";

    public static readonly IReadOnlyList<(string Key, string NameKey)> ProfileOptions =
    [
        (Manager, "ProfileManager"),
        (Engineer, "ProfileEngineer"),
        (Operator, "ProfileOperator"),
        (Programmer, "ProfileProgrammer"),
        (Administrator, "ProfileAdministrator"),
        (Observer, "ProfileObserver"),
        (Client, "ProfileClient"),
        (ClientOperator, "ProfileClientOperator")
    ];

    public static readonly IReadOnlyList<AccessPermissionDefinition> PermissionDefinitions =
    [
        new("AdminDashboard", "PermissionAdminDashboard"),
        new("ManageAdmins", "PermissionManageAdmins"),
        new("ManageClients", "PermissionManageClients"),
        new("ManageMachines", "PermissionManageMachines"),
        new("ManageLicenses", "PermissionManageLicenses"),
        new("MonthlyPasswords", "PermissionMonthlyPasswords"),
        new("QA", "PermissionQA"),
        new("Tickets", "PermissionTickets"),
        new("TimeTracking", "PermissionTimeTracking"),
        new("Settings", "PermissionSettings"),
        new("AccessProfiles", "PermissionAccessProfiles"),
        new("ClientCabinet", "PermissionClientCabinet"),
        new("CreateTickets", "PermissionCreateTickets"),
        new("CompanyUsers", "PermissionCompanyUsers"),
        new("OperatorQueue", "PermissionOperatorQueue"),
        new("ChatWrite", "PermissionChatWrite"),
        new("CloseTickets", "PermissionCloseTickets"),
        new("AssignOperatorsToTickets", "PermissionAssignOperatorsToTickets"),
        new("DeleteTickets", "PermissionDeleteTickets")
    ];

    private readonly ApplicationDbContext _db;
    private readonly UserManager<ApplicationUser> _userManager;

    public AccessProfileService(ApplicationDbContext db, UserManager<ApplicationUser> userManager)
    {
        _db = db;
        _userManager = userManager;
    }

    public async Task<List<AccessProfileRule>> GetProfilesAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _db.SystemSettings
            .Where(x => x.Key == SystemSettingKeys.AccessProfiles)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<AccessProfileRule>>(raw);
                if (parsed is { Count: > 0 })
                {
                    return MergeWithDefaults(parsed);
                }
            }
            catch
            {
                // Если JSON настроек поврежден, возвращаем безопасные дефолты.
            }
        }

        return CreateDefaultProfiles();
    }

    public async Task SaveProfilesAsync(IEnumerable<AccessProfileRule> profiles, CancellationToken cancellationToken = default)
    {
        var normalized = MergeWithDefaults(profiles.ToList());
        var json = JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = false });
        var setting = await _db.SystemSettings.FirstOrDefaultAsync(x => x.Key == SystemSettingKeys.AccessProfiles, cancellationToken);
        if (setting == null)
        {
            _db.SystemSettings.Add(new SystemSetting
            {
                Key = SystemSettingKeys.AccessProfiles,
                Value = json,
                UpdatedAt = DateTime.UtcNow
            });
        }
        else
        {
            setting.Value = json;
            setting.UpdatedAt = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task FillMissingUserProfilesAsync(CancellationToken cancellationToken = default)
    {
        var users = await _db.Users
            .Where(x => string.IsNullOrWhiteSpace(x.AccessProfile))
            .ToListAsync(cancellationToken);

        foreach (var user in users)
        {
            user.AccessProfile = await ResolveProfileKeyAsync(user, cancellationToken);
        }

        if (users.Count > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task MigrateClientProfilesAsync(CancellationToken cancellationToken = default)
    {
        var clients = await _db.Users.Where(x => x.ClientId != null)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var owners = clients.GroupBy(x => x.ClientId!.Value)
            .ToDictionary(x => x.Key, x => x.First().Id);
        var changed = false;
        foreach (var client in clients.Where(x => x.AccessProfile is Manager or Engineer))
        {
            client.AccessProfile = client.AccessProfile == Manager && owners[client.ClientId!.Value] == client.Id
                ? Client : ClientOperator;
            changed = true;
        }
        if (changed) await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> IsAllowedAsync(ClaimsPrincipal principal, string permission, CancellationToken cancellationToken = default)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var user = await _userManager.GetUserAsync(principal);
        if (user == null || AccountDeactivationService.IsDisabled(user))
        {
            return false;
        }

        var profileKey = await ResolveProfileKeyAsync(user, cancellationToken);
        var profiles = await GetProfilesAsync(cancellationToken);
        var profile = profiles.FirstOrDefault(x => x.Key.Equals(profileKey, StringComparison.OrdinalIgnoreCase))
            ?? profiles.First(x => x.Key == Observer);

        return profile.Permissions.TryGetValue(permission, out var allowed) && allowed;
    }

    public async Task<string> ResolveProfileKeyAsync(ApplicationUser user, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(user.AccessProfile))
        {
            return NormalizeProfileKey(user.AccessProfile);
        }

        var roles = await _userManager.GetRolesAsync(user);
        if (roles.Contains("Admin"))
        {
            return Administrator;
        }

        if (roles.Contains("Operator"))
        {
            return Operator;
        }

        return user.ClientId.HasValue ? Client : Manager;
    }

    public async Task<bool> CanRemoveAdministratorProfileAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        if (user.ClientId != null || AccountDeactivationService.IsDisabled(user)
            || await ResolveProfileKeyAsync(user, cancellationToken) != Administrator) return true;

        return await _db.Users.AnyAsync(x => x.Id != user.Id && x.ClientId == null
            && x.AccessProfile == Administrator
            && (x.LockoutEnd == null || x.LockoutEnd != AccountDeactivationService.DisabledUntil), cancellationToken);
    }

    public static string NormalizeProfileKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Observer;
        }

        var normalized = value.Trim();
        var option = ProfileOptions.FirstOrDefault(x =>
            x.Key.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || x.NameKey.Equals(normalized, StringComparison.OrdinalIgnoreCase));

        return string.IsNullOrWhiteSpace(option.Key) ? Observer : option.Key;
    }

    public static IReadOnlyList<(string Key, string Name)> GetProfileOptions(HttpContext context) =>
        ProfileOptions
            .Select(x => (x.Key, UiText.T(context, x.NameKey)))
            .ToList();

    public static IReadOnlyList<(string Key, string Name)> GetProfileOptions(HttpContext context, bool clientAccount) =>
        ProfileOptions
            .Where(x => clientAccount
                ? x.Key is Client or ClientOperator
                : x.Key is not (Client or ClientOperator))
            .Select(x => (x.Key, UiText.T(context, x.NameKey)))
            .ToList();

    public static string DisplayProfile(HttpContext context, string? value)
    {
        var key = NormalizeProfileKey(value);
        var nameKey = ProfileOptions.FirstOrDefault(x => x.Key == key).NameKey;
        return string.IsNullOrWhiteSpace(nameKey) ? key : UiText.T(context, nameKey);
    }

    public static string DisplayPermission(HttpContext context, AccessPermissionDefinition permission) =>
        UiText.T(context, permission.NameKey);

    public static string? PermissionForPath(PathString path)
    {
        var value = path.Value ?? string.Empty;
        if (value.StartsWith("/Admin/AccessProfiles", StringComparison.OrdinalIgnoreCase)) return "AccessProfiles";
        if (value.StartsWith("/Admin/NotificationRules", StringComparison.OrdinalIgnoreCase)) return "Settings";
        if (value.StartsWith("/Admin/WorkCalendar", StringComparison.OrdinalIgnoreCase)) return "Settings";
        if (value.StartsWith("/Admin/Admins", StringComparison.OrdinalIgnoreCase)) return "ManageAdmins";
        if (value.StartsWith("/Admin/Clients", StringComparison.OrdinalIgnoreCase)) return "ManageClients";
        if (value.StartsWith("/Admin/Machines", StringComparison.OrdinalIgnoreCase)) return "ManageMachines";
        if (value.StartsWith("/Admin/Components", StringComparison.OrdinalIgnoreCase)) return "ManageMachines";
        if (value.StartsWith("/Admin/ComponentDocuments", StringComparison.OrdinalIgnoreCase)) return "ManageMachines";
        if (value.StartsWith("/Admin/Licenses", StringComparison.OrdinalIgnoreCase)) return "ManageLicenses";
        if (value.StartsWith("/Admin/MonthlyPasswords", StringComparison.OrdinalIgnoreCase)) return "MonthlyPasswords";
        if (value.StartsWith("/Admin/Operators", StringComparison.OrdinalIgnoreCase)) return "ManageAdmins";
        if (value.StartsWith("/Admin/BotTest", StringComparison.OrdinalIgnoreCase)) return "QA";
        if (value.StartsWith("/Admin/IndexedChats", StringComparison.OrdinalIgnoreCase)) return "QA";
        if (value.StartsWith("/Admin/QA", StringComparison.OrdinalIgnoreCase)) return "QA";
        if (value.StartsWith("/Admin/Tickets", StringComparison.OrdinalIgnoreCase)) return "Tickets";
        if (value.StartsWith("/Admin/TimeTracking", StringComparison.OrdinalIgnoreCase)) return "TimeTracking";
        if (value.StartsWith("/Admin/ApiStatistics", StringComparison.OrdinalIgnoreCase)) return "Settings";
        if (value.StartsWith("/Admin/Settings", StringComparison.OrdinalIgnoreCase)) return "Settings";
        if (value.Equals("/Admin", StringComparison.OrdinalIgnoreCase) || value.StartsWith("/Admin/Index", StringComparison.OrdinalIgnoreCase)) return "AdminDashboard";
        if (value.StartsWith("/Client/NewTicket", StringComparison.OrdinalIgnoreCase)) return "CreateTickets";
        if (value.StartsWith("/Client/Users", StringComparison.OrdinalIgnoreCase)) return "CompanyUsers";
        if (value.StartsWith("/Client", StringComparison.OrdinalIgnoreCase)) return "ClientCabinet";
        if (value.StartsWith("/Operator/Ticket", StringComparison.OrdinalIgnoreCase)) return "Tickets";
        if (value.StartsWith("/Operator", StringComparison.OrdinalIgnoreCase)) return "OperatorQueue";
        if (value.StartsWith("/api/qa", StringComparison.OrdinalIgnoreCase)) return "QA";
        if (value.StartsWith("/api/search", StringComparison.OrdinalIgnoreCase)) return "QA";
        return null;
    }

    private static List<AccessProfileRule> MergeWithDefaults(List<AccessProfileRule> saved)
    {
        var defaults = CreateDefaultProfiles();
        foreach (var defaultProfile in defaults)
        {
            var current = saved.FirstOrDefault(x => x.Key.Equals(defaultProfile.Key, StringComparison.OrdinalIgnoreCase));
            if (current == null)
            {
                saved.Add(defaultProfile);
                continue;
            }

            current.Name = defaultProfile.Name;
            if (current.Permissions.Remove("ManageOperators", out var legacyOperatorAccess) && legacyOperatorAccess)
            {
                current.Permissions["ManageAdmins"] = true;
            }
            foreach (var permission in PermissionDefinitions)
            {
                current.Permissions.TryAdd(permission.Key, defaultProfile.Permissions[permission.Key]);
            }
        }

        return saved
            .Where(x => ProfileOptions.Any(p => p.Key == x.Key))
            .OrderBy(x => ProfileOptions.ToList().FindIndex(p => p.Key == x.Key))
            .ToList();
    }

    private static List<AccessProfileRule> CreateDefaultProfiles()
    {
        var all = PermissionDefinitions.ToDictionary(x => x.Key, _ => true);
        Dictionary<string, bool> Only(params string[] allowed) =>
            PermissionDefinitions.ToDictionary(x => x.Key, x => allowed.Contains(x.Key));

        return
        [
            new AccessProfileRule
            {
                Key = Manager,
                Name = "ProfileManager",
                Permissions = Only("ClientCabinet", "CreateTickets", "CompanyUsers", "ChatWrite")
            },
            new AccessProfileRule
            {
                Key = Engineer,
                Name = "ProfileEngineer",
                Permissions = Only("ClientCabinet", "CreateTickets", "ChatWrite")
            },
            new AccessProfileRule
            {
                Key = Operator,
                Name = "ProfileOperator",
                Permissions = Only("OperatorQueue", "Tickets", "ChatWrite", "CloseTickets")
            },
            new AccessProfileRule
            {
                Key = Programmer,
                Name = "ProfileProgrammer",
                Permissions = Only("AdminDashboard", "ManageMachines", "QA", "Tickets", "Settings", "ChatWrite")
            },
            new AccessProfileRule
            {
                Key = Administrator,
                Name = "ProfileAdministrator",
                Permissions = all
            },
            new AccessProfileRule
            {
                Key = Observer,
                Name = "ProfileObserver",
                Permissions = Only("AdminDashboard", "Tickets", "ClientCabinet", "OperatorQueue")
            },
            new AccessProfileRule
            {
                Key = Client,
                Name = "ProfileClient",
                Permissions = Only("ClientCabinet", "CreateTickets", "CompanyUsers", "ChatWrite")
            },
            new AccessProfileRule
            {
                Key = ClientOperator,
                Name = "ProfileClientOperator",
                Permissions = Only("ClientCabinet", "ChatWrite")
            }
        ];
    }
}

public sealed class AccessProfileRule
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public Dictionary<string, bool> Permissions { get; set; } = new();
}

public sealed record AccessPermissionDefinition(string Key, string NameKey);
