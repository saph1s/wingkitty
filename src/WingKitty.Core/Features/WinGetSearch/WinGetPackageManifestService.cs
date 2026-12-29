using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Security;
using WingKitty.Core.Storage;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Versioning;

namespace WingKitty.Core.Features.WinGetSearch;

public sealed record PackageManifestQuery(
    string PackageIdentifier,
    WinGetApiVersion NegotiatedVersion,
    string? VersionFilter = null,
    string? ChannelFilter = null,
    string? MarketFilter = null,
    string? RequestBaseUrl = null,
    IPAddress? RemoteIp = null);

public sealed class WinGetPackageManifestService(
    AppDbContext db,
    IDownloadUrlGenerator downloadUrlGenerator,
    HybridCache cache)
{
    private static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(5),
        LocalCacheExpiration = TimeSpan.FromMinutes(1),
    };

    public async Task<PackageManifestResponse?> GetPackageManifestAsync(
        Feed feed,
        PackageManifestQuery query,
        CancellationToken cancellationToken = default)
    {
        var targetFeeds = await WinGetFeedTargets.ResolveTargetFeedsAsync(db, feed, cancellationToken);
        if (targetFeeds.Count == 0)
            return null;

        var trimmedId = query.PackageIdentifier.Trim();
        var cacheTags = new HashSet<string>(StringComparer.Ordinal)
        {
            WingKittyCacheTags.Feed(feed.Slug),
            WingKittyCacheTags.Package(feed.Slug, trimmedId),
        };
        foreach (var targetSlug in targetFeeds.Select(target => target.Slug))
        {
            cacheTags.Add(WingKittyCacheTags.Feed(targetSlug));
            cacheTags.Add(WingKittyCacheTags.Package(targetSlug, trimmedId));
        }

        var cacheKey = $"wg:pkg:{feed.Slug}:{trimmedId.ToLowerInvariant()}";
        var cached = await cache.GetOrCreateAsync(
            cacheKey,
            (targetFeeds, trimmedId),
            async (state, ct) => await LoadCanonicalPackageAsync(state.targetFeeds, state.trimmedId, ct),
            CacheOptions,
            tags: cacheTags,
            cancellationToken: cancellationToken);

        if (cached is null || cached.Versions.Length == 0)
            return null;

        if (cached.SourceFeedAllowedCidrs.Length > 0 &&
            !CidrAllowlist.IsIpAllowed(query.RemoteIp, cached.SourceFeedAllowedCidrs))
        {
            return null;
        }

        var filteredVersions = await BuildFilteredVersionsAsync(feed, cached, query, cancellationToken);
        if (filteredVersions.Count == 0)
            return null;

        var manifestData = new PackageManifestData
        {
            PackageIdentifier = cached.PackageIdentifier,
            Versions = filteredVersions,
        };

        var downgraded = ManifestVersionDowngrader.DowngradeManifest(manifestData, query.NegotiatedVersion);
        if (downgraded.Versions is not { Count: > 0 })
            return null;

        return new PackageManifestResponse
        {
            Data = downgraded,
        };
    }

    private async Task<List<ManifestVersion>> BuildFilteredVersionsAsync(
        Feed feed,
        CachedPackageRecord cached,
        PackageManifestQuery query,
        CancellationToken cancellationToken)
    {
        var filteredVersions = new List<ManifestVersion>();

        foreach (var ver in cached.Versions.Where(v => MatchesVersionFilters(v, query)))
        {
            var resolved = await ResolveVersionManifestAsync(feed, cached.PackageId, ver, query, cancellationToken);
            if (resolved is not null)
                filteredVersions.Add(resolved);
        }

        return filteredVersions;
    }

    private static bool MatchesVersionFilters(CachedVersionRecord ver, PackageManifestQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.VersionFilter) &&
            !WinGetVersionComparer.Instance.Equals(ver.Version, query.VersionFilter.Trim()))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(query.ChannelFilter) ||
               string.Equals(ver.Channel, query.ChannelFilter.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ManifestVersion?> ResolveVersionManifestAsync(
        Feed feed,
        Guid packageId,
        CachedVersionRecord ver,
        PackageManifestQuery query,
        CancellationToken cancellationToken)
    {
        var manifestVersion = WinGetJsonSerializer.Deserialize<ManifestVersion>(ver.ManifestJson);
        if (manifestVersion is null)
            return null;

        var manifestInstallers = manifestVersion.Installers ?? [];
        var resolvedInstallers = new List<InstallerManifest>(manifestInstallers.Count);
        var marketFilter = query.MarketFilter?.Trim();

        for (var i = 0; i < manifestInstallers.Count; i++)
        {
            var instManifest = manifestInstallers[i];
            if (!string.IsNullOrEmpty(marketFilter) &&
                !WinGetMatchEvaluator.MatchesMarket(instManifest.Markets, marketFilter))
            {
                continue;
            }

            var instData = MatchInstallerData(instManifest, ver.Installers, i);
            var freshUrl = instData is not null
                ? await downloadUrlGenerator.GenerateInstallerUrlAsync(
                    new DownloadUrlTarget(
                        feed.Id,
                        feed.DeliveryMode,
                        packageId,
                        ver.Version,
                        instData.ExternalUrl,
                        instData.BlobSha256,
                        instData.BlobStorageKey,
                        instData.BlobOriginalFileName),
                    query.RequestBaseUrl,
                    cancellationToken)
                : instManifest.InstallerUrl;

            resolvedInstallers.Add(instManifest with { InstallerUrl = freshUrl ?? instManifest.InstallerUrl });
        }

        if (manifestInstallers.Count > 0 && resolvedInstallers.Count == 0)
            return null;

        return manifestVersion with { Installers = resolvedInstallers.Count > 0 ? resolvedInstallers : null };
    }

    private async Task<CachedPackageRecord?> LoadCanonicalPackageAsync(
        List<ResolvedTargetFeed> targetFeeds,
        string packageIdentifier,
        CancellationToken cancellationToken)
    {
        var targetFeedIds = targetFeeds.Select(t => t.Id).ToArray();
        var packages = await db.Packages
            .AsNoTracking()
            .Where(p => targetFeedIds.Contains(p.FeedId) && p.PackageIdentifier == packageIdentifier)
            .OrderBy(p => p.Id)
            .AsSplitQuery()
            .Select(p => new
            {
                p.Id,
                p.FeedId,
                p.PackageIdentifier,
                HasQuarantined = p.Versions.Any(v => v.Status == PackageVersionStatus.Quarantined),
                Versions = p.Versions
                    .Where(v => v.Status == PackageVersionStatus.Published)
                    .Select(v => new
                    {
                        v.Version,
                        v.Channel,
                        v.ManifestJson,
                        Installers = v.Installers.Select(i => new CachedInstallerRecord(
                            i.InstallerIdentifier,
                            i.Architecture,
                            i.InstallerSha256,
                            i.ExternalUrl,
                            i.BlobSha256,
                            i.Blob != null ? i.Blob.StorageKey : null,
                            i.Blob != null ? i.Blob.OriginalFileName : null)).ToArray(),
                    })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        var priorityMap = targetFeedIds
            .Select((id, idx) => (id, idx))
            .ToDictionary(x => x.id, x => x.idx);

        // Pick highest-priority member owning this package (Published OR Quarantined).
        // If that owner has only Quarantined versions, return null instead of falling through to lower-priority feeds.
        var package = packages
            .Where(p => p.Versions.Count > 0 || p.HasQuarantined)
            .OrderBy(p => priorityMap.GetValueOrDefault(p.FeedId, int.MaxValue))
            .FirstOrDefault();

        if (package is null || package.Versions.Count == 0)
            return null;

        var sourceCidrs = targetFeeds.FirstOrDefault(t => t.Id == package.FeedId)?.AllowedCidrs ?? [];

        var orderedVersions = package.Versions
            .OrderByDescending(v => v.Version, WinGetVersionComparer.Instance)
            .Select(v => new CachedVersionRecord(v.Version, v.Channel, v.ManifestJson, v.Installers))
            .ToArray();

        return new CachedPackageRecord(package.Id, package.PackageIdentifier, sourceCidrs, orderedVersions);
    }

    private static CachedInstallerRecord? MatchInstallerData(
        InstallerManifest manifest,
        IReadOnlyList<CachedInstallerRecord> items,
        int index)
    {
        if (!string.IsNullOrWhiteSpace(manifest.InstallerIdentifier))
        {
            var byId = items.FirstOrDefault(e =>
                string.Equals(e.InstallerIdentifier, manifest.InstallerIdentifier, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
                return byId;
        }

        if (!string.IsNullOrWhiteSpace(manifest.InstallerSha256))
        {
            var bySha = items.FirstOrDefault(e =>
                string.Equals(e.InstallerSha256, manifest.InstallerSha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Architecture, manifest.Architecture, StringComparison.OrdinalIgnoreCase));
            if (bySha is not null)
                return bySha;
        }

        return index >= 0 && index < items.Count ? items[index] : null;
    }

    private sealed record CachedPackageRecord(
        Guid PackageId,
        string PackageIdentifier,
        string[] SourceFeedAllowedCidrs,
        CachedVersionRecord[] Versions);

    private sealed record CachedVersionRecord(
        string Version,
        string? Channel,
        string ManifestJson,
        CachedInstallerRecord[] Installers);

    private sealed record CachedInstallerRecord(
        string? InstallerIdentifier,
        string Architecture,
        string InstallerSha256,
        string? ExternalUrl,
        string? BlobSha256,
        string? BlobStorageKey,
        string? BlobOriginalFileName);
}
