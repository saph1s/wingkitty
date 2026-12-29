using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Storage;

namespace WingKitty.Core.Features.Feeds;

public sealed partial class FeedService(
    AppDbContext db,
    BlobRegistryService blobRegistry,
    HybridCache cache,
    TimeProvider timeProvider)
{
    private static readonly HybridCacheEntryOptions CidrCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(2),
        LocalCacheExpiration = TimeSpan.FromSeconds(30),
    };

    private static readonly FrozenSet<string> ReservedSlugs = new[]
    {
        "topology",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}[a-z0-9]$", RegexOptions.Compiled)]
    private static partial Regex SlugRegex();

    public async Task<IReadOnlyList<FeedSummaryDto>> ListFeedsAsync(
        HashSet<Guid> readableFeedIds,
        CancellationToken cancellationToken = default)
    {
        if (readableFeedIds.Count == 0)
            return [];

        var feeds = await db.Feeds
            .AsNoTracking()
            .Where(f => readableFeedIds.Contains(f.Id))
            .OrderBy(f => f.Slug)
            .Select(f => new FeedSummaryDto(
                f.Id,
                f.Slug,
                f.DisplayName,
                f.Description,
                f.FeedType,
                f.AuthMode,
                f.DeliveryMode,
                f.AllowAnonymousCatalog,
                f.RequireAuthenticode,
                f.RequireFourEyesApproval,
                f.AllowedCidrs,
                f.Packages.Count,
                f.Packages.SelectMany(p => p.Versions).Count(v => v.Status == PackageVersionStatus.Published),
                f.CreatedAt,
                f.UpdatedAt,
                f.IsImmutable,
                f.AllowedAuthenticodeThumbprints))
            .ToListAsync(cancellationToken);

        return await EnrichVirtualFeedCountsAsync(feeds, cancellationToken);
    }

    public async Task<Feed?> FindBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        return await db.Feeds
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Slug == normalized, cancellationToken);
    }

    public async Task<string[]?> GetAllowedCidrsBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return null;

        var normalized = slug.Trim().ToLowerInvariant();
        return await cache.GetOrCreateAsync(
            $"cidr:feed-slug:{normalized}",
            normalized,
            async (s, ct) => await db.Feeds
                .AsNoTracking()
                .Where(f => f.Slug == s)
                .Select(f => f.AllowedCidrs)
                .FirstOrDefaultAsync(ct),
            CidrCacheOptions,
            tags: [WingKittyCacheTags.Feed(normalized)],
            cancellationToken: cancellationToken);
    }

    public async Task<string[]?> GetAllowedCidrsByIdAsync(Guid feedId, CancellationToken cancellationToken = default)
    {
        if (feedId == Guid.Empty)
            return null;

        return await cache.GetOrCreateAsync(
            $"cidr:feed-id:{feedId:N}",
            feedId,
            async (id, ct) => await db.Feeds
                .AsNoTracking()
                .Where(f => f.Id == id)
                .Select(f => f.AllowedCidrs)
                .FirstOrDefaultAsync(ct),
            CidrCacheOptions,
            tags: [WingKittyCacheTags.FeedId(feedId)],
            cancellationToken: cancellationToken);
    }

    public async Task<FeedSummaryDto?> GetSummaryBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        var summary = await db.Feeds
            .AsNoTracking()
            .Where(f => f.Slug == normalized)
            .Select(f => new FeedSummaryDto(
                f.Id,
                f.Slug,
                f.DisplayName,
                f.Description,
                f.FeedType,
                f.AuthMode,
                f.DeliveryMode,
                f.AllowAnonymousCatalog,
                f.RequireAuthenticode,
                f.RequireFourEyesApproval,
                f.AllowedCidrs,
                f.Packages.Count,
                f.Packages.SelectMany(p => p.Versions).Count(v => v.Status == PackageVersionStatus.Published),
                f.CreatedAt,
                f.UpdatedAt,
                f.IsImmutable,
                f.AllowedAuthenticodeThumbprints))
            .FirstOrDefaultAsync(cancellationToken);

        if (summary is null || summary.FeedType != FeedType.Virtual)
            return summary;

        var enriched = await EnrichVirtualFeedCountsAsync([summary], cancellationToken);
        return enriched[0];
    }

    public async Task<FeedSummaryDto> CreateFeedAsync(
        CreateFeedCommand command,
        CancellationToken cancellationToken = default)
    {
        var slug = command.Slug.Trim().ToLowerInvariant();
        if (!SlugRegex().IsMatch(slug))
        {
            throw new ArgumentException(
                "Feed slug must match ^[a-z0-9][a-z0-9-]{0,62}[a-z0-9]$ (2-64 lowercase letters, digits, hyphens).");
        }

        if (ReservedSlugs.Contains(slug))
            throw new ArgumentException($"Feed slug '{slug}' is reserved and cannot be used.");

        var cidrs = ValidateAndNormalizeCidrs(command.AllowedCidrs);
        var thumbprints = ValidateAndNormalizeThumbprints(command.AllowedAuthenticodeThumbprints);
        var exists = await db.Feeds.AnyAsync(f => f.Slug == slug, cancellationToken);
        if (exists)
            throw new InvalidOperationException($"Feed '{slug}' already exists.");

        var now = timeProvider.GetUtcNow();
        var isVirtual = command.FeedType == FeedType.Virtual;
        var feed = new Feed
        {
            Slug = slug,
            DisplayName = command.DisplayName.Trim(),
            Description = command.Description?.Trim(),
            FeedType = command.FeedType,
            AuthMode = command.AuthMode,
            DeliveryMode = isVirtual ? DeliveryMode.Inherit : command.DeliveryMode,
            AllowAnonymousCatalog = command.AllowAnonymousCatalog,
            RequireAuthenticode = !isVirtual && command.RequireAuthenticode,
            RequireFourEyesApproval = !isVirtual && command.RequireFourEyesApproval,
            IsImmutable = !isVirtual && command.IsImmutable,
            AllowedCidrs = cidrs,
            AllowedAuthenticodeThumbprints = isVirtual ? [] : thumbprints,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.Feeds.Add(feed);
        await db.SaveChangesAsync(cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(feed.Slug), cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.FeedId(feed.Id), cancellationToken);

        return new FeedSummaryDto(
            feed.Id,
            feed.Slug,
            feed.DisplayName,
            feed.Description,
            feed.FeedType,
            feed.AuthMode,
            feed.DeliveryMode,
            feed.AllowAnonymousCatalog,
            feed.RequireAuthenticode,
            feed.RequireFourEyesApproval,
            feed.AllowedCidrs,
            0,
            0,
            feed.CreatedAt,
            feed.UpdatedAt,
            feed.IsImmutable,
            feed.AllowedAuthenticodeThumbprints);
    }

    public async Task<FeedSummaryDto> UpdateFeedAsync(
        string slug,
        UpdateFeedCommand command,
        CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        var feed = await db.Feeds.FirstOrDefaultAsync(f => f.Slug == normalized, cancellationToken)
                   ?? throw new KeyNotFoundException($"Feed '{normalized}' was not found.");

        if (feed.IsImmutable && !command.IsImmutable)
            throw new InvalidOperationException($"Feed '{normalized}' is immutable and cannot be made mutable.");

        var isVirtual = feed.FeedType == FeedType.Virtual;
        feed.DisplayName = command.DisplayName.Trim();
        feed.Description = command.Description?.Trim();
        feed.AuthMode = command.AuthMode;
        feed.DeliveryMode = isVirtual ? DeliveryMode.Inherit : command.DeliveryMode;
        feed.AllowAnonymousCatalog = command.AllowAnonymousCatalog;
        feed.RequireAuthenticode = !isVirtual && command.RequireAuthenticode;
        feed.RequireFourEyesApproval = !isVirtual && command.RequireFourEyesApproval;
        feed.IsImmutable = !isVirtual && command.IsImmutable;
        feed.AllowedCidrs = ValidateAndNormalizeCidrs(command.AllowedCidrs);
        feed.AllowedAuthenticodeThumbprints =
            isVirtual ? [] : ValidateAndNormalizeThumbprints(command.AllowedAuthenticodeThumbprints);
        feed.UpdatedAt = timeProvider.GetUtcNow();

        await db.SaveChangesAsync(cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(feed.Slug), cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.FeedId(feed.Id), cancellationToken);

        return (await GetSummaryBySlugAsync(feed.Slug, cancellationToken))!;
    }

    public async Task DeleteFeedAsync(string slug, CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        var feed = await db.Feeds.FirstOrDefaultAsync(f => f.Slug == normalized, cancellationToken)
                   ?? throw new KeyNotFoundException($"Feed '{normalized}' was not found.");

        if (feed.IsImmutable)
        {
            var hasEverPublished = await db.PackageVersions
                .AsNoTracking()
                .AnyAsync(
                    v => v.Package.FeedId == feed.Id &&
                         (v.PublishedAt != null ||
                          v.Status == PackageVersionStatus.Published ||
                          v.Status == PackageVersionStatus.Quarantined),
                    cancellationToken);
            if (hasEverPublished)
            {
                throw new InvalidOperationException(
                    $"Immutable feed '{normalized}' contains published versions and cannot be deleted.");
            }
        }

        var hasPinned = await db.PackageVersions
            .AsNoTracking()
            .AnyAsync(v => v.Package.FeedId == feed.Id && v.IsPinned, cancellationToken);
        if (hasPinned)
        {
            throw new InvalidOperationException(
                $"Feed '{normalized}' contains pinned package versions; unpin them before deleting the feed.");
        }

        var isVirtualMember = await db.VirtualFeedMembers
            .AsNoTracking()
            .AnyAsync(m => m.TargetFeedId == feed.Id, cancellationToken);
        if (isVirtualMember)
        {
            throw new InvalidOperationException(
                $"Feed '{normalized}' is attached to one or more Virtual feeds; detach it first.");
        }

        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var installerBlobs = await db.Installers
            .AsNoTracking()
            .Where(i => i.PackageVersion.Package.FeedId == feed.Id && i.BlobSha256 != null)
            .Select(i => i.BlobSha256!)
            .ToListAsync(cancellationToken);

        var iconBlobs = await db.Packages
            .AsNoTracking()
            .Where(p => p.FeedId == feed.Id && p.IconBlobSha256 != null)
            .Select(p => p.IconBlobSha256!)
            .ToListAsync(cancellationToken);

        db.Feeds.Remove(feed);
        await db.SaveChangesAsync(cancellationToken);

        await blobRegistry.DecrementRefCountsAsync(installerBlobs.Concat(iconBlobs), cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(normalized), cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.FeedId(feed.Id), cancellationToken);
    }

    private async Task<IReadOnlyList<FeedSummaryDto>> EnrichVirtualFeedCountsAsync(
        List<FeedSummaryDto> feeds,
        CancellationToken cancellationToken)
    {
        var virtualIds = feeds.Where(f => f.FeedType == FeedType.Virtual).Select(f => f.Id).ToArray();
        if (virtualIds.Length == 0)
            return feeds;

        var memberships = await db.VirtualFeedMembers
            .AsNoTracking()
            .Where(m => virtualIds.Contains(m.VirtualFeedId))
            .OrderBy(m => m.Priority)
            .Select(m => new { m.VirtualFeedId, m.TargetFeedId, m.Priority })
            .ToListAsync(cancellationToken);

        if (memberships.Count == 0)
            return feeds;

        var targetFeedIds = memberships.Select(m => m.TargetFeedId).Distinct().ToArray();
        var memberPkgStats = await db.Packages
            .AsNoTracking()
            .Where(p => targetFeedIds.Contains(p.FeedId) &&
                        p.Versions.Any(v => v.Status == PackageVersionStatus.Published))
            .Select(p => new MemberPackageCount(
                p.FeedId,
                p.PackageIdentifier,
                p.Versions.Count(v => v.Status == PackageVersionStatus.Published)))
            .ToListAsync(cancellationToken);

        var byFeed = memberPkgStats
            .GroupBy(p => p.FeedId)
            .ToDictionary(g => g.Key, g => g.ToArray());

        var countsByVirtual = memberships
            .GroupBy(m => m.VirtualFeedId)
            .ToDictionary(
                g => g.Key,
                g => ComputeVirtualFeedPackageCounts(
                    g.OrderBy(m => m.Priority).Select(m => m.TargetFeedId),
                    byFeed));

        return feeds
            .Select(f => f.FeedType == FeedType.Virtual && countsByVirtual.TryGetValue(f.Id, out var c)
                ? f with { PackageCount = c.Packages, PublishedVersionCount = c.PublishedVersions }
                : f)
            .ToArray();
    }

    private static (int Packages, int PublishedVersions) ComputeVirtualFeedPackageCounts(
        IEnumerable<Guid> orderedTargetFeedIds,
        Dictionary<Guid, MemberPackageCount[]> byFeed)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var publishedVersions = 0;

        foreach (var targetFeedId in orderedTargetFeedIds)
        {
            if (!byFeed.TryGetValue(targetFeedId, out var pkgs))
                continue;

            foreach (var pkg in pkgs.Where(p => seenIds.Add(p.PackageIdentifier)))
                publishedVersions += pkg.PublishedCount;
        }

        return (seenIds.Count, publishedVersions);
    }

    private sealed record MemberPackageCount(Guid FeedId, string PackageIdentifier, int PublishedCount);

    public static string[] ValidateAndNormalizeCidrs(string[]? cidrs)
    {
        if (cidrs is null || cidrs.Length == 0)
            return [];

        return cidrs
            .Where(raw => !string.IsNullOrWhiteSpace(raw))
            .Select(NormalizeSingleCidr)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string[] ValidateAndNormalizeThumbprints(string[]? thumbprints)
    {
        if (thumbprints is null || thumbprints.Length == 0)
            return [];

        return thumbprints
            .Where(raw => !string.IsNullOrWhiteSpace(raw))
            .Select(NormalizeSingleThumbprint)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string NormalizeSingleCidr(string raw)
    {
        var trimmed = raw.Trim();
        if (IPNetwork.TryParse(trimmed, out var network))
            return network.ToString();

        if (IPAddress.TryParse(trimmed, out var ip))
        {
            var prefix = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            return $"{ip}/{prefix}";
        }

        throw new ArgumentException($"Invalid CIDR or IP address: '{trimmed}'.");
    }

    private static string NormalizeSingleThumbprint(string raw)
    {
        var cleaned = raw.Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Trim()
            .ToLowerInvariant();

        if (cleaned.Length != 64 || !cleaned.All(char.IsAsciiHexDigitLower))
        {
            throw new ArgumentException(
                $"Invalid certificate thumbprint '{raw}'. Expected 64-character SHA-256 hex digest.");
        }

        return cleaned;
    }
}
