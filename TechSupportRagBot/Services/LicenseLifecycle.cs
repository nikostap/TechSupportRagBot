using TechSupportRagBot.Models;

namespace TechSupportRagBot.Services;

public static class LicenseLifecycle
{
    public static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    public static bool IsCurrent(License license, DateTime now) =>
        license.IsActive && (license.ExpiresAt == null || license.ExpiresAt > now);

    public static IQueryable<License> Current(this IQueryable<License> licenses, DateTime now) =>
        licenses.Where(x => x.IsActive && (x.ExpiresAt == null || x.ExpiresAt > now));

    public static IQueryable<License> Archived(this IQueryable<License> licenses, DateTime now) =>
        licenses.Where(x => !x.IsActive || x.ExpiresAt <= now);

    public static string StatusKey(License license, DateTime now)
    {
        if (!license.IsActive) return "LicenseInactive";
        if (license.ExpiresAt <= now) return "LicenseExpired";
        return license.IsActivated ? "LicenseInForce" : "Issued";
    }

    public static DateTime MoscowDate(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Moscow).Date;

    public static string ExpiryDate(HttpContext context, DateTime? utc) => utc.HasValue
        ? MoscowDate(utc.Value).ToString("dd.MM.yyyy")
        : UiText.T(context, "NoExpiry");
}
