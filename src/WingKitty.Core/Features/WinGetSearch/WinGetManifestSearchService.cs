using System.Net;
using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Security;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Versioning;

namespace WingKitty.Core.Features.WinGetSearch;

public sealed class WinGetManifestSearchService(AppDbContext db)
{
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 100;
    private const int MaxCandidatePackages = 2_000;

    public async Task<ManifestSearchResponse?> SearchAsync(
        Feed feed,
        ManifestSearchRequest request,
        string? continuationToken,
        IPAddress? remoteIp = null,
        CancellationToken cancellationToken = default)
    {
        var targetFeeds = await WinGetFeedTargets.ResolveTargetFeedsAsync(db, feed, cancellationToken);
        if (targetFeeds.Count == 0)
            return null;

        var maxResults = Math.Clamp(request.MaximumResults ?? DefaultPageSize, 1, MaxPageSize);
        var offset = WinGetMatchEvaluator.DecodeContinuationOffset(continuationToken);

        var permittedFeedIds = targetFeeds
            .Where(t => t.AllowedCidrs.Length == 0 || CidrAllowlist.IsIpAllowed(remoteIp, t.AllowedCidrs))
            .Select(t => t.Id)
            .ToArray();

        if (permittedFeedIds.Length == 0)
            return null;

        var query = await BuildBaseCandidateQueryAsync(feed, targetFeeds, permittedFeedIds, cancellationToken);
        if (query is null)
            return null;

        var hasQuery = !string.IsNullOrWhiteSpace(request.Query?.KeyWord);
        var hasInclusions = request.Inclusions is { Count: > 0 };
        var hasFilters = request.Filters is { Count: > 0 };
        var isUnfilteredListing = request.FetchAllManifests == true || (!hasQuery && !hasInclusions && !hasFilters);

        if (isUnfilteredListing)
        {
            var paged = await LoadCandidatePackagesAsync(
                query.OrderBy(p => p.PackageIdentifier).Skip(offset).Take(maxResults + 1),
                includeManifestJson: false,
                cancellationToken);

            if (paged.Count == 0)
                return null;

            var hasMore = paged.Count > maxResults;
            var pageSlice = hasMore ? paged.Take(maxResults) : paged;
            return new ManifestSearchResponse
            {
                Data = pageSlice.Select(ToSearchPackageDto).ToArray(),
                ContinuationToken = hasMore ? WinGetMatchEvaluator.EncodeContinuationOffset(offset + maxResults) : null,
            };
        }

        query = ApplyDatabasePrefilters(query, request, hasQuery, hasInclusions);

        var needsManifestJson = RequestUsesMarketFilter(request);
        var candidates = await LoadCandidatePackagesAsync(
            query.OrderBy(p => p.PackageIdentifier).Take(MaxCandidatePackages),
            needsManifestJson,
            cancellationToken);

        var matched = candidates
            .Where(pkg => WinGetMatchEvaluator.MatchesSearchRequest(pkg, request, hasQuery, hasInclusions, hasFilters))
            .OrderBy(pkg => pkg.PackageIdentifier, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matched.Count == 0 || offset >= matched.Count)
            return null;

        var pageItems = matched.Skip(offset).Take(maxResults).ToList();
        var nextOffset = offset + pageItems.Count;
        var nextToken = nextOffset < matched.Count ? WinGetMatchEvaluator.EncodeContinuationOffset(nextOffset) : null;

        return new ManifestSearchResponse
        {
            Data = pageItems.Select(ToSearchPackageDto).ToArray(),
            ContinuationToken = nextToken,
        };
    }

    private async Task<IQueryable<Package>?> BuildBaseCandidateQueryAsync(
        Feed feed,
        List<ResolvedTargetFeed> targetFeeds,
        Guid[] permittedFeedIds,
        CancellationToken cancellationToken)
    {
        if (feed.FeedType != FeedType.Virtual)
        {
            return db.Packages
                .AsNoTracking()
                .Where(p => p.FeedId == feed.Id &&
                            p.Versions.Any(v => v.Status == PackageVersionStatus.Published));
        }

        if (db.Database.IsRelational())
        {
            // Resolve priority winners & quarantine shadowing in PostgreSQL, then enforce member-feed CIDR
            // permissions on the winning owner so CIDR-restricted or quarantined higher-priority packages
            // never fall through to lower-priority member feeds.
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
                                AND m."VirtualFeedId" = {feed.Id}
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
                .AsNoTracking()
                .Where(p => permittedFeedIds.Contains(p.FeedId));
        }

        var targetFeedIds = targetFeeds.Select(t => t.Id).ToArray();
        var priorityMap = targetFeedIds
            .Select((id, idx) => (id, idx))
            .ToDictionary(x => x.id, x => x.idx);

        var virtualRows = await db.Packages
            .AsNoTracking()
            .Where(p => targetFeedIds.Contains(p.FeedId) &&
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

        var permittedSet = permittedFeedIds.ToHashSet();
        var winningIds = virtualRows
            .GroupBy(p => p.PackageIdentifier, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(p => priorityMap.GetValueOrDefault(p.FeedId, int.MaxValue)).First())
            .Where(p => p.HasPublished && permittedSet.Contains(p.FeedId))
            .Select(p => p.Id)
            .ToArray();

        return winningIds.Length == 0
            ? null
            : db.Packages.AsNoTracking().Where(p => winningIds.Contains(p.Id));
    }

    private static bool RequestUsesMarketFilter(ManifestSearchRequest request) =>
        (request.Inclusions?.Any(f =>
            string.Equals(f.PackageMatchField, "Market", StringComparison.OrdinalIgnoreCase)) ?? false) ||
        (request.Filters?.Any(f =>
            string.Equals(f.PackageMatchField, "Market", StringComparison.OrdinalIgnoreCase)) ?? false);

    private static IQueryable<Package> ApplyDatabasePrefilters(
        IQueryable<Package> query,
        ManifestSearchRequest request,
        bool hasQuery,
        bool hasInclusions)
    {
        if (request.FetchAllManifests == true)
            return query;

        if (hasQuery && !hasInclusions)
            return ApplyKeywordPrefilter(query, request.Query!);

        if (!hasQuery && hasInclusions && request.Inclusions!.Count == 1)
            return ApplySingleInclusionPrefilter(query, request.Inclusions[0]);

        return query;
    }

    private static IQueryable<Package> ApplyKeywordPrefilter(IQueryable<Package> query, SearchRequestMatch requestQuery)
    {
        var term = requestQuery.KeyWord!.Trim().ToLowerInvariant();
        var matchType = requestQuery.MatchType ?? "Substring";

        if (WinGetMatchEvaluator.IsTrigramOrSubstringCompatible(matchType))
        {
            return query.Where(p =>
                p.Versions.Any(v =>
                    v.Status == PackageVersionStatus.Published &&
                    (v.SearchText.Contains(term) || EF.Functions.TrigramsAreSimilar(v.SearchText, term))));
        }

        if (string.Equals(matchType, "StartsWith", StringComparison.OrdinalIgnoreCase))
        {
            return query.Where(p =>
                p.Versions.Any(v => v.Status == PackageVersionStatus.Published && v.SearchText.Contains(term)));
        }

        return query;
    }

    private static IQueryable<Package> ApplySingleInclusionPrefilter(
        IQueryable<Package> query,
        SearchRequestPackageMatchFilter single)
    {
        var keyword = single.RequestMatch?.KeyWord?.Trim();
        var matchType = single.RequestMatch?.MatchType ?? "CaseInsensitive";
        var isExactOrCi = string.Equals(matchType, "Exact", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(matchType, "CaseInsensitive", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(keyword) &&
            isExactOrCi &&
            string.Equals(single.PackageMatchField, "PackageIdentifier", StringComparison.OrdinalIgnoreCase))
        {
            // Push exact/case-insensitive PackageIdentifier lookup down to PostgreSQL citext index.
            return query.Where(p => p.PackageIdentifier == keyword);
        }

        return query;
    }

    private static Task<List<SearchCandidatePackage>> LoadCandidatePackagesAsync(
        IQueryable<Package> query,
        bool includeManifestJson,
        CancellationToken cancellationToken) =>
        query
            .AsSplitQuery()
            .Select(p => new SearchCandidatePackage(
                p.FeedId,
                p.PackageIdentifier,
                p.DefaultName,
                p.DefaultPublisher,
                p.Versions
                    .Where(v => v.Status == PackageVersionStatus.Published)
                    .Select(v => new SearchCandidateVersion(
                        v.Version,
                        v.Channel,
                        v.SearchText,
                        v.Tags,
                        v.Monikers,
                        v.Commands,
                        includeManifestJson ? v.ManifestJson : null,
                        v.Installers.Select(i => new SearchCandidateInstaller(
                            i.InstallerType,
                            i.NestedInstallerType,
                            i.ProductCode,
                            i.UpgradeCode,
                            i.PackageFamilyName,
                            i.ArpEntries)).ToList()))
                    .ToList()))
            .ToListAsync(cancellationToken);

    private static ManifestSearchPackage ToSearchPackageDto(SearchCandidatePackage pkg)
    {
        var versions = pkg.Versions
            .OrderByDescending(v => v.Version, WinGetVersionComparer.Instance)
            .Select(v =>
            {
                var pfn = v.Installers
                    .Select(i => i.PackageFamilyName)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var productCodes = v.Installers
                    .SelectMany(i => (i.ArpEntries ?? [])
                        .Select(a => a.ProductCode)
                        .Prepend(i.ProductCode))
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var upgradeCodes = v.Installers
                    .SelectMany(i => (i.ArpEntries ?? [])
                        .Select(a => a.UpgradeCode)
                        .Prepend(i.UpgradeCode))
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var arpVersions = v.Installers
                    .SelectMany(i => (i.ArpEntries ?? []).Select(a => a.DisplayVersion))
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                return new ManifestSearchVersion
                {
                    PackageVersion = v.Version,
                    Channel = string.IsNullOrWhiteSpace(v.Channel) ? null : v.Channel,
                    PackageFamilyNames = pfn.Length > 0 ? pfn : null,
                    ProductCodes = productCodes.Length > 0 ? productCodes : null,
                    UpgradeCodes = upgradeCodes.Length > 0 ? upgradeCodes : null,
                    AppsAndFeaturesEntryVersions = arpVersions.Length > 0 ? arpVersions : null,
                };
            })
            .ToArray();

        return new ManifestSearchPackage
        {
            PackageIdentifier = pkg.PackageIdentifier,
            PackageName = pkg.DefaultName,
            Publisher = pkg.DefaultPublisher,
            Versions = versions,
        };
    }
}
