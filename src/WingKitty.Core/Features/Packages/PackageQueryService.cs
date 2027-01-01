using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Rbac;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Versioning;

namespace WingKitty.Core.Features.Packages;

public sealed class PackageQueryService(AppDbContext db)
{
    public async Task<PackageListPageDto> ListPackagesForFeedAsync(
        Feed feed,
        bool includeUnpublished,
        string? searchQuery,
        int page,
        int pageSize,
        IReadOnlyList<string>? allowedPackagePrefixes = null,
        IReadOnlyList<string>? unpublishedPackagePrefixes = null,
        CancellationToken cancellationToken = default)
    {
        if (feed.FeedType != FeedType.Virtual)
        {
            return await ListPackagesAsync(
                feed.Id,
                includeUnpublished,
                searchQuery,
                page,
                pageSize,
                allowedPackagePrefixes,
                unpublishedPackagePrefixes,
                cancellationToken);
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var winningQuery = await BuildVirtualWinningPackagesQueryAsync(feed.Id, cancellationToken);
        if (winningQuery is null)
            return new PackageListPageDto([], 0, page, pageSize);

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var term = searchQuery.Trim().ToLowerInvariant();
            winningQuery = winningQuery.Where(p =>
                p.Versions.Any(v =>
                    v.Status == PackageVersionStatus.Published &&
                    (v.SearchText.Contains(term) ||
                     EF.Functions.TrigramsAreSimilar(v.SearchText, term))));
        }

        var orderedWinning = winningQuery
            .OrderByDescending(p => p.UpdatedAt)
            .ThenBy(p => p.PackageIdentifier);

        int totalCount;
        IQueryable<Package> pagedWinning;

        if (allowedPackagePrefixes is not null)
        {
            var allCandidates = await orderedWinning
                .Select(p => new { p.Id, p.PackageIdentifier })
                .ToListAsync(cancellationToken);

            var permitted = allCandidates
                .Where(p => allowedPackagePrefixes.Any(prefix =>
                    RbacService.MatchesPackagePrefix(p.PackageIdentifier, prefix)))
                .ToList();

            totalCount = permitted.Count;
            var pageIds = permitted
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(p => p.Id)
                .ToArray();

            if (pageIds.Length == 0)
                return new PackageListPageDto([], totalCount, page, pageSize);

            pagedWinning = db.Packages
                .AsNoTracking()
                .Where(p => pageIds.Contains(p.Id))
                .OrderByDescending(p => p.UpdatedAt)
                .ThenBy(p => p.PackageIdentifier);
        }
        else
        {
            totalCount = await orderedWinning.CountAsync(cancellationToken);
            if (totalCount == 0)
                return new PackageListPageDto([], 0, page, pageSize);

            pagedWinning = orderedWinning
                .Skip((page - 1) * pageSize)
                .Take(pageSize);
        }

        var pageItems = await pagedWinning
            .AsSplitQuery()
            .Select(p => new
            {
                p.Id,
                p.PackageIdentifier,
                p.DefaultName,
                p.DefaultPublisher,
                p.UpdatedAt,
                Versions = p.Versions
                    .Where(v => v.Status == PackageVersionStatus.Published)
                    .Select(v => new { v.Version, v.Status, v.Tags })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        var pkgIds = pageItems.Select(x => x.Id).ToArray();
        var downloadsByPkg = await GetDownloadsByPackageIdsAsync(pkgIds, feedIdFilter: null, cancellationToken);

        var items = pageItems.Select(p =>
        {
            var latest = p.Versions
                .OrderByDescending(v => v.Version, WinGetVersionComparer.Instance)
                .FirstOrDefault();

            return new PackageListItemDto(
                p.Id,
                p.PackageIdentifier,
                p.DefaultName,
                p.DefaultPublisher,
                latest?.Version,
                latest?.Status,
                p.Versions.Count,
                downloadsByPkg.GetValueOrDefault(p.Id),
                latest?.Tags ?? [],
                p.UpdatedAt);
        }).ToArray();

        return new PackageListPageDto(items, totalCount, page, pageSize);
    }

    public async Task<PackageListPageDto> ListPackagesAsync(
        Guid feedId,
        bool includeUnpublished,
        string? searchQuery,
        int page,
        int pageSize,
        IReadOnlyList<string>? allowedPackagePrefixes = null,
        IReadOnlyList<string>? unpublishedPackagePrefixes = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var hasUnpublishedPrefixes = !includeUnpublished && unpublishedPackagePrefixes is { Count: > 0 };

        var query = db.Packages
            .AsNoTracking()
            .Where(p => p.FeedId == feedId);

        if (!includeUnpublished && !hasUnpublishedPrefixes)
            query = query.Where(p => p.Versions.Any(v => v.Status == PackageVersionStatus.Published));

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var term = searchQuery.Trim().ToLowerInvariant();
            query = query.Where(p =>
                p.Versions.Any(v =>
                    (includeUnpublished || hasUnpublishedPrefixes || v.Status == PackageVersionStatus.Published) &&
                    (v.SearchText.Contains(term) ||
                     EF.Functions.TrigramsAreSimilar(v.SearchText, term))));
        }

        var orderedQuery = query
            .OrderByDescending(p => p.UpdatedAt)
            .ThenBy(p => p.PackageIdentifier);

        int totalCount;
        List<Guid>? filteredPageIds = null;

        if (allowedPackagePrefixes is not null || hasUnpublishedPrefixes)
        {
            var allCandidateIds = await orderedQuery
                .Select(p => new
                {
                    p.Id,
                    p.PackageIdentifier,
                    HasPublished = p.Versions.Any(v => v.Status == PackageVersionStatus.Published),
                })
                .ToListAsync(cancellationToken);

            var permitted = allCandidateIds
                .Where(p =>
                {
                    if (allowedPackagePrefixes is not null &&
                        !allowedPackagePrefixes.Any(prefix =>
                            RbacService.MatchesPackagePrefix(p.PackageIdentifier, prefix)))
                    {
                        return false;
                    }

                    if (includeUnpublished || p.HasPublished)
                        return true;

                    return unpublishedPackagePrefixes is not null &&
                           unpublishedPackagePrefixes.Any(prefix =>
                               RbacService.MatchesPackagePrefix(p.PackageIdentifier, prefix));
                })
                .ToList();

            totalCount = permitted.Count;
            filteredPageIds = permitted
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(p => p.Id)
                .ToList();

            if (filteredPageIds.Count == 0)
                return new PackageListPageDto([], totalCount, page, pageSize);
        }
        else
        {
            totalCount = await orderedQuery.CountAsync(cancellationToken);
            if (totalCount == 0)
                return new PackageListPageDto([], 0, page, pageSize);
        }

        var pageQuery = filteredPageIds is not null
            ? db.Packages
                .AsNoTracking()
                .Where(p => filteredPageIds.Contains(p.Id))
                .OrderByDescending(p => p.UpdatedAt)
                .ThenBy(p => p.PackageIdentifier)
            : orderedQuery
                .Skip((page - 1) * pageSize)
                .Take(pageSize);

        var rawItems = await pageQuery
            .AsSplitQuery()
            .Select(p => new
            {
                p.Id,
                p.PackageIdentifier,
                p.DefaultName,
                p.DefaultPublisher,
                p.UpdatedAt,
                Versions = p.Versions
                    .Where(v => includeUnpublished || hasUnpublishedPrefixes || v.Status == PackageVersionStatus.Published)
                    .Select(v => new { v.Version, v.Status, v.Tags })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        var pkgIds = rawItems.Select(x => x.Id).ToArray();
        var downloadsByPkg = await GetDownloadsByPackageIdsAsync(pkgIds, feedIdFilter: null, cancellationToken);

        var items = rawItems.Select(p =>
        {
            var canSeeUnpublished = includeUnpublished ||
                                    (unpublishedPackagePrefixes is not null &&
                                     unpublishedPackagePrefixes.Any(prefix =>
                                         RbacService.MatchesPackagePrefix(p.PackageIdentifier, prefix)));

            var visibleVersions = canSeeUnpublished
                ? p.Versions
                : p.Versions.Where(v => v.Status == PackageVersionStatus.Published).ToList();

            var latest = visibleVersions
                .OrderByDescending(v => v.Version, WinGetVersionComparer.Instance)
                .FirstOrDefault();

            return new PackageListItemDto(
                p.Id,
                p.PackageIdentifier,
                p.DefaultName,
                p.DefaultPublisher,
                latest?.Version,
                latest?.Status,
                visibleVersions.Count,
                downloadsByPkg.GetValueOrDefault(p.Id),
                latest?.Tags ?? [],
                p.UpdatedAt);
        }).ToArray();

        return new PackageListPageDto(items, totalCount, page, pageSize);
    }

    public async Task<PackageDetailDto?> GetPackageDetailAsync(
        Feed feed,
        string packageIdentifier,
        bool includeUnpublished,
        CancellationToken cancellationToken = default)
    {
        var effectiveFeedId = feed.Id;
        var effectiveIncludeUnpublished = includeUnpublished;
        if (feed.FeedType == FeedType.Virtual)
        {
            var resolved = await ResolveVirtualPackageFeedIdAsync(feed.Id, packageIdentifier.Trim(), cancellationToken);
            if (!resolved.HasValue)
                return null;

            effectiveFeedId = resolved.Value;
            effectiveIncludeUnpublished = false;
        }

        var trimmedId = packageIdentifier.Trim();
        var package = await db.Packages
            .AsNoTracking()
            .Where(p => p.FeedId == effectiveFeedId && p.PackageIdentifier == trimmedId)
            .OrderBy(p => p.Id)
            .Select(p => new
            {
                p.Id,
                p.PackageIdentifier,
                p.DefaultName,
                p.DefaultPublisher,
                p.CreatedAt,
                p.UpdatedAt,
                Versions = p.Versions
                    .Where(v => effectiveIncludeUnpublished || v.Status == PackageVersionStatus.Published)
                    .Select(v => new
                    {
                        v.Id,
                        v.Version,
                        v.Channel,
                        v.Status,
                        v.QuarantineReason,
                        v.DefaultLocale,
                        v.Tags,
                        v.Monikers,
                        v.Commands,
                        v.IsPinned,
                        v.CreatedByUserId,
                        v.CreatedAt,
                        v.PublishedAt,
                        InstallerCount = v.Installers.Count,
                    })
                    .ToList(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (package is null || (!effectiveIncludeUnpublished && package.Versions.Count == 0))
            return null;

        var orderedVersions = package.Versions
            .OrderByDescending(v => v.Version, WinGetVersionComparer.Instance)
            .ToArray();

        string? shortDesc = null;
        string? license = null;
        if (orderedVersions.Length > 0)
        {
            var latestVersionId = orderedVersions[0].Id;
            var latestManifestJson = await db.PackageVersions
                .AsNoTracking()
                .Where(v => v.Id == latestVersionId)
                .Select(v => v.ManifestJson)
                .FirstOrDefaultAsync(cancellationToken);

            if (!string.IsNullOrWhiteSpace(latestManifestJson))
            {
                var latestManifest = WinGetJsonSerializer.Deserialize<ManifestVersion>(latestManifestJson);
                shortDesc = latestManifest?.DefaultLocale.ShortDescription;
                license = latestManifest?.DefaultLocale.License;
            }
        }

        var totalDownloads = await db.DownloadDailyStats
            .AsNoTracking()
            .Where(s => s.PackageId == package.Id)
            .SumAsync(s => (long?)s.DownloadCount, cancellationToken) ?? 0L;

        return new PackageDetailDto(
            package.Id,
            feed.Id,
            feed.Slug,
            package.PackageIdentifier,
            package.DefaultName,
            package.DefaultPublisher,
            shortDesc,
            license,
            totalDownloads,
            package.CreatedAt,
            package.UpdatedAt,
            orderedVersions.Select(v => new VersionSummaryDto(
                v.Id,
                v.Version,
                v.Channel,
                v.Status,
                v.QuarantineReason,
                v.DefaultLocale,
                v.Tags,
                v.Monikers,
                v.Commands,
                v.IsPinned,
                v.CreatedByUserId,
                v.CreatedAt,
                v.PublishedAt,
                v.InstallerCount)).ToArray());
    }

    public async Task<PackageVersionDetailDto?> GetVersionDetailForFeedAsync(
        Feed feed,
        string packageIdentifier,
        string version,
        bool includeUnpublished,
        CancellationToken cancellationToken = default)
    {
        if (feed.FeedType != FeedType.Virtual)
        {
            return await GetVersionDetailAsync(feed.Id, packageIdentifier, version, includeUnpublished,
                cancellationToken);
        }

        var resolvedFeedId =
            await ResolveVirtualPackageFeedIdAsync(feed.Id, packageIdentifier.Trim(), cancellationToken);
        if (!resolvedFeedId.HasValue)
            return null;

        return await GetVersionDetailAsync(
            resolvedFeedId.Value, packageIdentifier, version, includeUnpublished: false, cancellationToken);
    }

    public async Task<PackageVersionDetailDto?> GetVersionDetailAsync(
        Guid feedId,
        string packageIdentifier,
        string version,
        bool includeUnpublished,
        CancellationToken cancellationToken = default)
    {
        var trimmedId = packageIdentifier.Trim();
        var trimmedVersion = version.Trim();
        var entity = await db.PackageVersions
            .AsNoTracking()
            .Include(v => v.Package)
            .Include(v => v.Installers)
            .ThenInclude(i => i.Blob)
            .OrderBy(v => v.Id)
            .FirstOrDefaultAsync(
                v => v.Package.FeedId == feedId &&
                     v.Package.PackageIdentifier == trimmedId &&
                     v.Version == trimmedVersion,
                cancellationToken);

        if (entity is null || (!includeUnpublished && entity.Status != PackageVersionStatus.Published))
            return null;

        var manifest = WinGetJsonSerializer.Deserialize<ManifestVersion>(entity.ManifestJson)
                       ?? new ManifestVersion
                       {
                           PackageVersion = entity.Version,
                           DefaultLocale = new DefaultLocaleManifest { PackageLocale = entity.DefaultLocale },
                       };

        return new PackageVersionDetailDto(
            entity.Id,
            entity.Package.PackageIdentifier,
            entity.Version,
            entity.Channel,
            entity.Status,
            entity.QuarantineReason,
            entity.DefaultLocale,
            entity.Tags,
            entity.Monikers,
            entity.Commands,
            entity.IsPinned,
            entity.CreatedByUserId,
            entity.CreatedAt,
            entity.PublishedAt,
            manifest,
            entity.Installers
                .OrderBy(i => i.Architecture, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.InstallerType, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Id)
                .Select(i => new InstallerDetailDto(
                    i.Id,
                    i.InstallerIdentifier,
                    i.Architecture,
                    i.InstallerType,
                    i.NestedInstallerType,
                    i.Scope,
                    i.InstallerLocale,
                    i.BlobSha256,
                    i.InstallerSha256,
                    i.Blob?.SizeBytes,
                    i.Blob?.OriginalFileName,
                    i.ExternalUrl,
                    i.ProductCode,
                    i.UpgradeCode,
                    i.PackageFamilyName,
                    i.Switches,
                    i.ArpEntries,
                    i.ExpectedReturnCodes,
                    i.ScanStatus,
                    i.Authenticode,
                    i.LinkHealthStatus,
                    i.LastCheckedAt)).ToArray());
    }

    private async Task<IQueryable<Package>?> BuildVirtualWinningPackagesQueryAsync(
        Guid virtualFeedId,
        CancellationToken cancellationToken)
    {
        if (db.Database.IsRelational())
        {
            // Resolve priority winners & quarantine shadowing directly in PostgreSQL using DISTINCT ON
            // so Virtual feeds never materialize all member packages into RAM.
            return db.Packages
                .FromSql(
                    $"""
                     SELECT p.*
                     FROM packages p
                     WHERE p."Id" IN (
                         SELECT ranked."Id"
                         FROM (
                             SELECT DISTINCT ON (p2."PackageIdentifier")
                                 p2."Id",
                                 EXISTS (
                                     SELECT 1 FROM package_versions pv_pub
                                     WHERE pv_pub."PackageId" = p2."Id"
                                       AND pv_pub."Status" = 'Published'
                                 ) AS has_published
                             FROM packages p2
                             INNER JOIN virtual_feed_members m
                                 ON m."TargetFeedId" = p2."FeedId"
                                AND m."VirtualFeedId" = {virtualFeedId}
                             WHERE EXISTS (
                                 SELECT 1 FROM package_versions pv
                                 WHERE pv."PackageId" = p2."Id"
                                   AND pv."Status" IN ('Published', 'Quarantined')
                             )
                             ORDER BY p2."PackageIdentifier", m."Priority" ASC
                         ) ranked
                         WHERE ranked.has_published
                     )
                     """)
                .AsNoTracking();
        }

        var memberFeedIds = await db.VirtualFeedMembers
            .AsNoTracking()
            .Where(m => m.VirtualFeedId == virtualFeedId)
            .OrderBy(m => m.Priority)
            .Select(m => m.TargetFeedId)
            .ToListAsync(cancellationToken);

        if (memberFeedIds.Count == 0)
            return null;

        var priorityMap = memberFeedIds
            .Select((id, idx) => (id, idx))
            .ToDictionary(x => x.id, x => x.idx);

        var candidateRows = await db.Packages
            .AsNoTracking()
            .Where(p => memberFeedIds.Contains(p.FeedId) &&
                        p.Versions.Any(v =>
                            v.Status == PackageVersionStatus.Published ||
                            v.Status == PackageVersionStatus.Quarantined))
            .Select(p => new
            {
                p.Id,
                p.FeedId,
                p.PackageIdentifier,
                HasPublished = p.Versions.Any(v => v.Status == PackageVersionStatus.Published),
            })
            .ToListAsync(cancellationToken);

        var winningIds = candidateRows
            .GroupBy(p => p.PackageIdentifier, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(p => priorityMap.GetValueOrDefault(p.FeedId, int.MaxValue)).First())
            .Where(p => p.HasPublished)
            .Select(p => p.Id)
            .ToArray();

        return winningIds.Length == 0
            ? null
            : db.Packages.AsNoTracking().Where(p => winningIds.Contains(p.Id));
    }

    private async Task<Guid?> ResolveVirtualPackageFeedIdAsync(
        Guid virtualFeedId,
        string packageIdentifier,
        CancellationToken cancellationToken)
    {
        var memberFeedIds = await db.VirtualFeedMembers
            .AsNoTracking()
            .Where(m => m.VirtualFeedId == virtualFeedId)
            .OrderBy(m => m.Priority)
            .Select(m => m.TargetFeedId)
            .ToListAsync(cancellationToken);

        if (memberFeedIds.Count == 0)
            return null;

        var candidates = await db.Packages
            .AsNoTracking()
            .Where(p => memberFeedIds.Contains(p.FeedId) &&
                        p.PackageIdentifier == packageIdentifier &&
                        p.Versions.Any(v =>
                            v.Status == PackageVersionStatus.Published ||
                            v.Status == PackageVersionStatus.Quarantined))
            .Select(p => new
            {
                p.FeedId,
                HasPublished = p.Versions.Any(v => v.Status == PackageVersionStatus.Published),
            })
            .ToListAsync(cancellationToken);

        var byFeedId = candidates.ToDictionary(c => c.FeedId, c => c.HasPublished);
        foreach (var memberId in memberFeedIds)
        {
            if (byFeedId.TryGetValue(memberId, out var hasPublished))
                // If highest-priority owner has only Quarantined versions, shadow lower-priority feeds.
                return hasPublished ? memberId : null;
        }

        return null;
    }

    private async Task<Dictionary<Guid, long>> GetDownloadsByPackageIdsAsync(
        Guid[] pkgIds,
        Guid? feedIdFilter,
        CancellationToken cancellationToken)
    {
        if (pkgIds.Length == 0)
            return new Dictionary<Guid, long>();

        var stats = db.DownloadDailyStats
            .AsNoTracking()
            .Where(s => pkgIds.Contains(s.PackageId));

        if (feedIdFilter.HasValue)
            stats = stats.Where(s => s.FeedId == feedIdFilter.Value);

        return await stats
            .GroupBy(s => s.PackageId)
            .Select(g => new { PackageId = g.Key, Total = g.Sum(x => x.DownloadCount) })
            .ToDictionaryAsync(x => x.PackageId, x => x.Total, cancellationToken);
    }
}
