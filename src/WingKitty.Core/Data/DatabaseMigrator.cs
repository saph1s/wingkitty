using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace WingKitty.Core.Data;

/// <summary>
/// Safely applies EF Core migrations under a PostgreSQL session advisory lock so
/// multiple stateless replicas starting concurrently never race on DDL statements.
/// </summary>
public static partial class DatabaseMigrator
{
    private const long MigrationAdvisoryLockKey = 749182640192837465L;

    public static async Task MigrateAsync(
        AppDbContext dbContext,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        await dbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_lock({MigrationAdvisoryLockKey})",
                cancellationToken);

            try
            {
                var pending = (await dbContext.Database.GetPendingMigrationsAsync(cancellationToken)).ToArray();
                if (pending.Length == 0)
                {
                    LogSchemaUpToDate(logger);
                    return;
                }

                if (logger.IsEnabled(LogLevel.Information))
                {
                    var migrationList = string.Join(", ", pending);
                    LogApplyingMigrations(logger, pending.Length, migrationList);
                }

                await dbContext.Database.MigrateAsync(cancellationToken);
                LogMigrationsApplied(logger);
            }
            finally
            {
                await dbContext.Database.ExecuteSqlAsync(
                    $"SELECT pg_advisory_unlock({MigrationAdvisoryLockKey})",
                    CancellationToken.None);
            }
        }
        finally
        {
            await dbContext.Database.CloseConnectionAsync();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "PostgreSQL schema is up to date.")]
    private static partial void LogSchemaUpToDate(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Applying {Count} pending EF Core migration(s): {Migrations}")]
    private static partial void LogApplyingMigrations(ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Information, Message = "PostgreSQL migrations applied successfully.")]
    private static partial void LogMigrationsApplied(ILogger logger);
}
