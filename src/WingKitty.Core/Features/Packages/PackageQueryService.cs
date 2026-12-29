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
        CancellationToken cancellationToken = default)
    {
        if (feed.FeedType != FeedType.Virtual)
        {
            return await ListPackagesAsync(
                feed.Id, includeUnpublished, searchQuery, page, pageSize, allowedPackagePrefixes, cancellationToken);
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var memberFeedIds = await db.VirtualFeedMembers
            .AsNoTracking()
            .Where(m => m.VirtualFeedId == feed.Id)
            .OrderBy(m => m.Priority)
            .Select(m => m.TargetFeedId)
            .ToListAsync(cancellationToken);

        if (memberFeedIds.Count == 0)
            return new PackageListPageDto([], 0, page, pageSize);

        var priorityMap = memberFeedIds
            .Select((id, idx) => (id, idx))
            .ToDictionary(x => x.id, x => x.idx);

        // Step 1: Resolve winning (PackageIdentifier -> highest-priority member FeedId) BEFORE search filtering
        // so shadowed lower-priority packages can never leak into Virtual feed search results.
        var publishedRows = await db.Packages
            .AsNoTracking()
            .Where(p => memberFeedIds.Contains(p.FeedId) &&
                        p.Versions.Any(v => v.Status == PackageVersionStatus.Published))
            .Select(p => new { p.Id, p.FeedId, p.PackageIdentifier, p.UpdatedAt })
            .ToListAsync(cancellationToken);

        var winningPackageIds = publishedRows
            .GroupBy(p => p.PackageIdentifier, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(p => priorityMap.GetValueOrDefault(p.FeedId, int.MaxValue)).First())
            .Where(p => allowedPackagePrefixes is null ||
                        allowedPackagePrefixes.Any(prefix =>
                            RbacService.MatchesPackagePrefix(p.PackageIdentifier, prefix)))
            .Select(p => p.Id)
            .ToArray();

        if (winningPackageIds.Length == 0)
            return new PackageListPageDto([], 0, page, pageSize);

        var winningQuery = db.Packages
            .AsNoTracking()
            .Where(p => winningPackageIds.Contains(p.Id));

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

        var totalCount = await orderedWinning.CountAsync(cancellationToken);
        if (totalCount == 0)
            return new PackageListPageDto([], 0, page, pageSize);

        var pageItems = await orderedWinning
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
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
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = db.Packages
            .AsNoTracking()
            .Where(p => p.FeedId == feedId);

        if (!includeUnpublished)
            query = query.Where(p => p.Versions.Any(v => v.Status == PackageVersionStatus.Published));

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var term = searchQuery.Trim().ToLowerInvariant();
            query = query.Where(p =>
                p.Versions.Any(v =>
                    (includeUnpublished || v.Status == PackageVersionStatus.Published) &&
                    (v.SearchText.Contains(term) ||
                     EF.Functions.TrigramsAreSimilar(v.SearchText, term))));
        }

        var orderedQuery = query
            .OrderByDescending(p => p.UpdatedAt)
            .ThenBy(p => p.PackageIdentifier);

        int totalCount;
        List<Guid>? filteredPageIds = null;

        if (allowedPackagePrefixes is not null)
        {
            var allCandidateIds = await orderedQuery
                .Select(p => new { p.Id, p.PackageIdentifier })
                .ToListAsync(cancellationToken);

            var permitted = allCandidateIds
                .Where(p => allowedPackagePrefixes.Any(prefix =>
                    RbacService.MatchesPackagePrefix(p.PackageIdentifier, prefix)))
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
                    .Where(v => includeUnpublished || v.Status == PackageVersionStatus.Published)
                    .Select(v => new { v.Version, v.Status, v.Tags })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        var pkgIds = rawItems.Select(x => x.Id).ToArray();
        var downloadsByPkg = await GetDownloadsByPackageIdsAsync(pkgIds, feedIdFilter: null, cancellationToken);

        var items = rawItems.Select(p =>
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
                    i.Authenticode)).ToArray());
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

        var matchingFeedIds = await db.Packages
            .AsNoTracking()
            .Where(p => memberFeedIds.Contains(p.FeedId) &&
                        p.PackageIdentifier == packageIdentifier &&
                        p.Versions.Any(v => v.Status == PackageVersionStatus.Published))
            .Select(p => p.FeedId)
            .ToHashSetAsync(cancellationToken);

        var winner = memberFeedIds.FirstOrDefault(id => matchingFeedIds.Contains(id));
        return winner != Guid.Empty ? winner : null;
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
