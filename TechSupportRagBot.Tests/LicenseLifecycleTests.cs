using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TechSupportRagBot.Data;
using TechSupportRagBot.Models;
using TechSupportRagBot.Services;

namespace TechSupportRagBot.Tests;

public sealed class LicenseLifecycleTests
{
    [Fact]
    public async Task Current_and_archive_are_disjoint_and_expiry_boundary_changes_status()
    {
        var now = new DateTime(2026, 12, 2, 21, 0, 0, DateTimeKind.Utc);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var client = new Client { Name = "Test" };
        var machine = new Machine { Name = "Machine", Model = "ALF", SerialNumber = "033", LicenseKey = "machine-test" };
        db.AddRange(client, machine);
        db.Licenses.AddRange(
            new License { Key = "activated", Client = client, Machine = machine, IsActivated = true, ExpiresAt = now.AddMinutes(1) },
            new License { Key = "issued", Client = client, Machine = machine },
            new License { Key = "expired", Client = client, Machine = machine, IsActivated = true, ExpiresAt = now },
            new License { Key = "inactive", Client = client, Machine = machine, IsActive = false });
        await db.SaveChangesAsync();

        var current = await db.Licenses.Current(now).OrderBy(x => x.Key).ToListAsync();
        var archived = await db.Licenses.Archived(now).OrderBy(x => x.Key).ToListAsync();
        Assert.Equal(new[] { "activated", "issued" }, current.Select(x => x.Key));
        Assert.Equal(new[] { "expired", "inactive" }, archived.Select(x => x.Key));
        Assert.Equal(new[] { "LicenseInForce", "Issued" }, current.Select(x => LicenseLifecycle.StatusKey(x, now)));
        Assert.Equal(new[] { "LicenseExpired", "LicenseInactive" }, archived.Select(x => LicenseLifecycle.StatusKey(x, now)));
        Assert.Equal("LicenseInForce", LicenseLifecycle.StatusKey(archived[0], now.AddTicks(-1)));
        Assert.Equal(new DateTime(2026, 12, 3), LicenseLifecycle.MoscowDate(now));
    }
}
