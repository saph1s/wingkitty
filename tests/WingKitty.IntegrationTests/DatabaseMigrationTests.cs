using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Security;
using Xunit;

namespace WingKitty.IntegrationTests;

public sealed class DatabaseMigrationTests
{
    [Fact]
    public async Task Migrations_ApplyCleanlyOnPostgreSql18_WithUuidV7AndSeededRoles()
    {
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable("WINGKITTY_RUN_CONTAINER_TESTS"), "true",
                StringComparison.OrdinalIgnoreCase),
            "Set WINGKITTY_RUN_CONTAINER_TESTS=true with a running Podman/Docker engine to execute PostgreSQL 18 Testcontainers tests.");

        var ct = TestContext.Current.CancellationToken;

        await using var container = new PostgreSqlBuilder("postgres:18-alpine")
            .WithDatabase("wingkitty_test")
            .WithUsername("wingkitty")
            .WithPassword("wingkitty")
            .Build();

        await container.StartAsync(ct);

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(container.GetConnectionString(), npgsql =>
            {
                npgsql.SetPostgresVersion(18, 0);
                npgsql.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
            })
            .Options;

        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync(ct);

        var roles = await db.Roles.AsNoTracking().ToListAsync(ct);
        Assert.Equal(SystemRoles.All.Count, roles.Count);

        var feed = new Feed
        {
            Slug = "corp-prod",
            DisplayName = "Corporate Production",
        };
        db.Feeds.Add(feed);
        await db.SaveChangesAsync(ct);

        Assert.Equal(7, feed.Id.Version);
    }
}
