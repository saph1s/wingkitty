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
                     EF.Functions.TrigramsAreSimilar(v.SearchText, term) ||
                     EF.Functions.TrigramsSimilarity(v.SearchText, term) > 0.2)));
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
        }
        else
        {
            totalCount = await orderedQuery.CountAsync(cancellationToken);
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
        var downloadsByPkg = pkgIds.Length > 0
            ? await db.DownloadDailyStats
                .AsNoTracking()
                .Where(s => s.FeedId == feedId && pkgIds.Contains(s.PackageId))
                .GroupBy(s => s.PackageId)
                .Select(g => new { PackageId = g.Key, Total = g.Sum(x => x.DownloadCount) })
                .ToDictionaryAsync(x => x.PackageId, x => x.Total, cancellationToken)
            : new Dictionary<Guid, long>();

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
        var trimmedId = packageIdentifier.Trim();
        var package = await db.Packages
            .AsNoTracking()
            .Where(p => p.FeedId == feed.Id && p.PackageIdentifier == trimmedId)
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
                    .Where(v => includeUnpublished || v.Status == PackageVersionStatus.Published)
                    .Select(v => new
                    {
                        v.Id,
                        v.Version,
                        v.Channel,
                        v.Status,
                        v.QuarantineReason,
                        v.DefaultLocale,
                        v.ManifestJson,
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

        if (package is null || (!includeUnpublished && package.Versions.Count == 0))
            return null;

        var orderedVersions = package.Versions
            .OrderByDescending(v => v.Version, WinGetVersionComparer.Instance)
            .ToArray();

        string? shortDesc = null;
        string? license = null;
        if (orderedVersions.Length > 0)
        {
            var latestManifest = WinGetJsonSerializer.Deserialize<ManifestVersion>(orderedVersions[0].ManifestJson);
            shortDesc = latestManifest?.DefaultLocale.ShortDescription;
            license = latestManifest?.DefaultLocale.License;
        }

        var totalDownloads = await db.DownloadDailyStats
            .AsNoTracking()
            .Where(s => s.FeedId == feed.Id && s.PackageId == package.Id)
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

    public async Task<PackageVersionDetailDto?> GetVersionDetailAsync(
        Guid feedId,
        string packageIdentifier,
        string version,
        bool includeUnpublished,
        CancellationToken cancellationToken = default)
    {
        var trimmedId = packageIdentifier.Trim();
        var entity = await db.PackageVersions
            .AsNoTracking()
            .Include(v => v.Package)
            .Include(v => v.Installers)
            .ThenInclude(i => i.Blob)
            .OrderBy(v => v.Id)
            .FirstOrDefaultAsync(
                v => v.Package.FeedId == feedId &&
                     v.Package.PackageIdentifier == trimmedId &&
                     v.Version == version,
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
            entity.Installers.Select(i => new InstallerDetailDto(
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
                i.ScanStatus)).ToArray());
    }
}
