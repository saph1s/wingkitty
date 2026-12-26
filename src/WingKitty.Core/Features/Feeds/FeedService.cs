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
    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$", RegexOptions.Compiled)]
    private static partial Regex SlugRegex();

    public async Task<IReadOnlyList<FeedSummaryDto>> ListFeedsAsync(
        HashSet<Guid> readableFeedIds,
        CancellationToken cancellationToken = default)
    {
        if (readableFeedIds.Count == 0)
            return [];

        return await db.Feeds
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
                f.UpdatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<Feed?> FindBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        return await db.Feeds
            .AsNoTracking()
            .FirstOrDefaultAsync(f => f.Slug == normalized, cancellationToken);
    }

    public async Task<FeedSummaryDto?> GetSummaryBySlugAsync(string slug, CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        return await db.Feeds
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
                f.UpdatedAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<FeedSummaryDto> CreateFeedAsync(
        CreateFeedCommand command,
        CancellationToken cancellationToken = default)
    {
        var slug = command.Slug.Trim().ToLowerInvariant();
        if (!SlugRegex().IsMatch(slug))
        {
            throw new ArgumentException(
                "Feed slug must match ^[a-z0-9][a-z0-9-]{0,62}[a-z0-9]$ (lowercase letters, digits, hyphens).");
        }

        var cidrs = ValidateAndNormalizeCidrs(command.AllowedCidrs);
        var exists = await db.Feeds.AnyAsync(f => f.Slug == slug, cancellationToken);
        if (exists)
            throw new InvalidOperationException($"Feed '{slug}' already exists.");

        var now = timeProvider.GetUtcNow();
        var feed = new Feed
        {
            Slug = slug,
            DisplayName = command.DisplayName.Trim(),
            Description = command.Description?.Trim(),
            FeedType = command.FeedType,
            AuthMode = command.AuthMode,
            DeliveryMode = command.DeliveryMode,
            AllowAnonymousCatalog = command.AllowAnonymousCatalog,
            RequireAuthenticode = command.RequireAuthenticode,
            RequireFourEyesApproval = command.RequireFourEyesApproval,
            AllowedCidrs = cidrs,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.Feeds.Add(feed);
        await db.SaveChangesAsync(cancellationToken);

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
            feed.UpdatedAt);
    }

    public async Task<FeedSummaryDto> UpdateFeedAsync(
        string slug,
        UpdateFeedCommand command,
        CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        var feed = await db.Feeds.FirstOrDefaultAsync(f => f.Slug == normalized, cancellationToken)
                   ?? throw new KeyNotFoundException($"Feed '{normalized}' was not found.");

        feed.DisplayName = command.DisplayName.Trim();
        feed.Description = command.Description?.Trim();
        feed.AuthMode = command.AuthMode;
        feed.DeliveryMode = command.DeliveryMode;
        feed.AllowAnonymousCatalog = command.AllowAnonymousCatalog;
        feed.RequireAuthenticode = command.RequireAuthenticode;
        feed.RequireFourEyesApproval = command.RequireFourEyesApproval;
        feed.AllowedCidrs = ValidateAndNormalizeCidrs(command.AllowedCidrs);
        feed.UpdatedAt = timeProvider.GetUtcNow();

        await db.SaveChangesAsync(cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(feed.Slug), cancellationToken);

        return (await GetSummaryBySlugAsync(feed.Slug, cancellationToken))!;
    }

    public async Task DeleteFeedAsync(string slug, CancellationToken cancellationToken = default)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        var feed = await db.Feeds.FirstOrDefaultAsync(f => f.Slug == normalized, cancellationToken)
                   ?? throw new KeyNotFoundException($"Feed '{normalized}' was not found.");

        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var blobHashes = await db.Installers
            .AsNoTracking()
            .Where(i => i.PackageVersion.Package.FeedId == feed.Id && i.BlobSha256 != null)
            .Select(i => i.BlobSha256!)
            .ToListAsync(cancellationToken);

        db.Feeds.Remove(feed);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var sha in blobHashes)
            await blobRegistry.DecrementRefCountAsync(sha, cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(normalized), cancellationToken);
    }

    public static string[] ValidateAndNormalizeCidrs(string[]? cidrs)
    {
        if (cidrs is null || cidrs.Length == 0)
            return [];

        var result = new List<string>(cidrs.Length);
        foreach (var raw in cidrs)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var trimmed = raw.Trim();
            if (IPNetwork.TryParse(trimmed, out var network))
            {
                result.Add(network.ToString());
                continue;
            }

            if (IPAddress.TryParse(trimmed, out var ip))
            {
                var prefix = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
                result.Add($"{ip}/{prefix}");
                continue;
            }

            throw new ArgumentException($"Invalid CIDR or IP address: '{trimmed}'.");
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
