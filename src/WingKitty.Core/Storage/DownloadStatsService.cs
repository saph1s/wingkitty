using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WingKitty.Core.Data;

namespace WingKitty.Core.Storage;

public sealed partial class DownloadStatsService(
    AppDbContext db,
    TimeProvider timeProvider,
    ILogger<DownloadStatsService> logger)
{
    public async Task RecordDownloadAsync(
        Guid feedId,
        Guid packageId,
        string packageVersion,
        long bytesTransferred,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
            var safeBytes = Math.Max(0L, bytesTransferred);

            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO download_daily_stats ("Day", "FeedId", "PackageId", "PackageVersion", "DownloadCount", "BytesTransferred")
                 VALUES ({today}, {feedId}, {packageId}, {packageVersion}, 1, {safeBytes})
                 ON CONFLICT ("Day", "FeedId", "PackageId", "PackageVersion")
                 DO UPDATE SET
                     "DownloadCount" = download_daily_stats."DownloadCount" + 1,
                     "BytesTransferred" = download_daily_stats."BytesTransferred" + EXCLUDED."BytesTransferred"
                 """,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogStatsFailed(logger, ex, feedId, packageId, packageVersion);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to record download stats for feed {FeedId}, package {PackageId} ({Version})")]
    private static partial void LogStatsFailed(
        ILogger logger,
        Exception exception,
        Guid feedId,
        Guid packageId,
        string version);
}
