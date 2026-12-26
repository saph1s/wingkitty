using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Features.Dashboard;

public sealed record DailyDownloadPoint(DateOnly Day, long Downloads, long BytesTransferred);

public sealed record TopPackageStat(
    string FeedSlug,
    string PackageIdentifier,
    string PackageName,
    long Downloads);

public sealed record DashboardSummaryDto(
    int TotalFeeds,
    int TotalPackages,
    int PublishedVersions,
    int PendingApprovalVersions,
    long TotalDownloads30d,
    long CasPhysicalBytes,
    long CasLogicalBytes,
    long DedupSavedBytes,
    int UniqueBlobCount,
    IReadOnlyList<DailyDownloadPoint> DailyDownloads,
    IReadOnlyList<TopPackageStat> TopPackages);

public sealed class DashboardService(AppDbContext db, TimeProvider timeProvider)
{
    public async Task<DashboardSummaryDto> GetSummaryAsync(
        HashSet<Guid> readableFeedIds,
        CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var since = today.AddDays(-29);

        if (readableFeedIds.Count == 0)
        {
            return new DashboardSummaryDto(
                0, 0, 0, 0, 0, 0, 0, 0, 0,
                BuildContinuousDailySeries(since, today, []),
                []);
        }

        var totalFeeds = readableFeedIds.Count;
        var totalPackages = await db.Packages
            .AsNoTracking()
            .CountAsync(p => readableFeedIds.Contains(p.FeedId), cancellationToken);

        var publishedVersions = await db.PackageVersions
            .AsNoTracking()
            .CountAsync(
                v => readableFeedIds.Contains(v.Package.FeedId) && v.Status == PackageVersionStatus.Published,
                cancellationToken);

        var pendingApprovalVersions = await db.PackageVersions
            .AsNoTracking()
            .CountAsync(
                v => readableFeedIds.Contains(v.Package.FeedId) && v.Status == PackageVersionStatus.PendingApproval,
                cancellationToken);

        // Aggregate CAS storage metrics strictly across blobs referenced by the user's readable feeds (in SQL).
        var readableInstallerBlobs = db.Installers
            .AsNoTracking()
            .Where(i => i.BlobSha256 != null && readableFeedIds.Contains(i.PackageVersion.Package.FeedId));

        var logicalBytes = await readableInstallerBlobs
            .SumAsync(i => (long?)i.Blob!.SizeBytes, cancellationToken) ?? 0L;

        var physicalAgg = await db.Blobs
            .AsNoTracking()
            .Where(b => readableInstallerBlobs.Any(i => i.BlobSha256 == b.Sha256))
            .GroupBy(_ => 1)
            .Select(g => new
            {
                PhysicalBytes = g.Sum(b => b.SizeBytes),
                UniqueCount = g.Count(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        var physicalBytes = physicalAgg?.PhysicalBytes ?? 0L;
        var uniqueBlobCount = physicalAgg?.UniqueCount ?? 0;
        var dedupSaved = Math.Max(0L, logicalBytes - physicalBytes);

        var rawDaily = await db.DownloadDailyStats
            .AsNoTracking()
            .Where(s => readableFeedIds.Contains(s.FeedId) && s.Day >= since)
            .GroupBy(s => s.Day)
            .Select(g => new DailyDownloadPoint(g.Key, g.Sum(x => x.DownloadCount), g.Sum(x => x.BytesTransferred)))
            .ToListAsync(cancellationToken);

        var dailySeries = BuildContinuousDailySeries(since, today, rawDaily);
        var totalDownloads30d = rawDaily.Sum(d => d.Downloads);

        var topRaw = await db.DownloadDailyStats
            .AsNoTracking()
            .Where(s => readableFeedIds.Contains(s.FeedId) && s.Day >= since)
            .GroupBy(s => new { s.FeedId, s.PackageId })
            .Select(g => new { g.Key.FeedId, g.Key.PackageId, Downloads = g.Sum(x => x.DownloadCount) })
            .OrderByDescending(x => x.Downloads)
            .Take(8)
            .ToListAsync(cancellationToken);

        var topPkgIds = topRaw.Select(x => x.PackageId).Distinct().ToArray();
        var pkgMeta = topPkgIds.Length > 0
            ? await db.Packages
                .AsNoTracking()
                .Where(p => topPkgIds.Contains(p.Id))
                .Select(p => new { p.Id, FeedSlug = p.Feed.Slug, p.PackageIdentifier, p.DefaultName })
                .ToDictionaryAsync(x => x.Id, cancellationToken)
            : [];

        var topPackages = topRaw
            .Where(x => pkgMeta.ContainsKey(x.PackageId))
            .Select(x =>
            {
                var meta = pkgMeta[x.PackageId];
                return new TopPackageStat(meta.FeedSlug, meta.PackageIdentifier, meta.DefaultName, x.Downloads);
            })
            .ToArray();

        return new DashboardSummaryDto(
            totalFeeds,
            totalPackages,
            publishedVersions,
            pendingApprovalVersions,
            totalDownloads30d,
            physicalBytes,
            logicalBytes,
            dedupSaved,
            uniqueBlobCount,
            dailySeries,
            topPackages);
    }

    private static DailyDownloadPoint[] BuildContinuousDailySeries(
        DateOnly start,
        DateOnly end,
        IReadOnlyList<DailyDownloadPoint> points)
    {
        var map = points.ToDictionary(p => p.Day);
        var result = new List<DailyDownloadPoint>(30);
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            result.Add(map.TryGetValue(day, out var existing)
                ? existing
                : new DailyDownloadPoint(day, 0, 0));
        }

        return [.. result];
    }
}
