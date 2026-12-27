using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Versioning;

namespace WingKitty.Core.Features.WinGetSearch;

public sealed class WinGetManifestSearchService(AppDbContext db)
{
    private const int DefaultPageSize = 20;
    private const int MaxPageSize = 100;

    public async Task<ManifestSearchResponse?> SearchAsync(
        Feed feed,
        ManifestSearchRequest request,
        string? continuationToken,
        CancellationToken cancellationToken = default)
    {
        var targetFeedIds = await WinGetFeedTargets.ResolveTargetFeedIdsAsync(db, feed, cancellationToken);
        if (targetFeedIds.Count == 0)
            return null;

        var maxResults = Math.Clamp(request.MaximumResults ?? DefaultPageSize, 1, MaxPageSize);
        var offset = WinGetMatchEvaluator.DecodeContinuationOffset(continuationToken);

        var query = db.Packages
            .AsNoTracking()
            .Where(p => targetFeedIds.Contains(p.FeedId) &&
                        p.Versions.Any(v => v.Status == PackageVersionStatus.Published));

        var hasQuery = !string.IsNullOrWhiteSpace(request.Query?.KeyWord);
        var hasInclusions = request.Inclusions is { Count: > 0 };
        var hasFilters = request.Filters is { Count: > 0 };

        if (request.FetchAllManifests != true && hasQuery && !hasInclusions)
        {
            var term = request.Query!.KeyWord!.Trim().ToLowerInvariant();
            var matchType = request.Query.MatchType ?? "Substring";
            if (WinGetMatchEvaluator.IsTrigramOrSubstringCompatible(matchType))
            {
                query = query.Where(p =>
                    p.Versions.Any(v =>
                        v.Status == PackageVersionStatus.Published &&
                        (v.SearchText.Contains(term) ||
                         EF.Functions.TrigramsAreSimilar(v.SearchText, term) ||
                         EF.Functions.TrigramsSimilarity(v.SearchText, term) > 0.15)));
            }
            else if (string.Equals(matchType, "StartsWith", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(p =>
                    p.Versions.Any(v =>
                        v.Status == PackageVersionStatus.Published &&
                        v.SearchText.Contains(term)));
            }
        }
        else if (request.FetchAllManifests != true && !hasQuery && hasInclusions && request.Inclusions!.Count == 1)
        {
            var single = request.Inclusions[0];
            var keyword = single.RequestMatch?.KeyWord?.Trim();
            var matchType = single.RequestMatch?.MatchType ?? "CaseInsensitive";
            if (!string.IsNullOrWhiteSpace(keyword) &&
                string.Equals(single.PackageMatchField, "PackageIdentifier", StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(matchType, "Exact", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(matchType, "CaseInsensitive", StringComparison.OrdinalIgnoreCase)))
            {
                // Push exact/case-insensitive PackageIdentifier lookup down to PostgreSQL citext index.
                query = query.Where(p => p.PackageIdentifier == keyword);
            }
        }

        var candidates = await query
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
                        v.ManifestJson,
                        v.Installers.Select(i => new SearchCandidateInstaller(
                            i.InstallerType,
                            i.NestedInstallerType,
                            i.ProductCode,
                            i.UpgradeCode,
                            i.PackageFamilyName,
                            i.ArpEntries)).ToList()))
                    .ToList()))
            .ToListAsync(cancellationToken);

        var priorityMap = targetFeedIds
            .Select((id, idx) => (id, idx))
            .ToDictionary(x => x.id, x => x.idx);

        var deduped = candidates
            .GroupBy(c => c.PackageIdentifier, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(c => priorityMap.GetValueOrDefault(c.FeedId, int.MaxValue)).First())
            .Where(pkg => request.FetchAllManifests == true ||
                          WinGetMatchEvaluator.MatchesSearchRequest(pkg, request, hasQuery, hasInclusions, hasFilters))
            .OrderBy(pkg => pkg.PackageIdentifier, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (deduped.Count == 0 || offset >= deduped.Count)
            return null;

        var pageItems = deduped.Skip(offset).Take(maxResults).ToList();
        var nextOffset = offset + pageItems.Count;
        var nextToken = nextOffset < deduped.Count ? WinGetMatchEvaluator.EncodeContinuationOffset(nextOffset) : null;

        return new ManifestSearchResponse
        {
            Data = pageItems.Select(ToSearchPackageDto).ToArray(),
            ContinuationToken = nextToken,
        };
    }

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
