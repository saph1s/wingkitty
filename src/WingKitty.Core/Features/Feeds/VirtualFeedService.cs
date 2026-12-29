using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Features.Feeds;

public sealed record VirtualFeedMemberDto(
    Guid TargetFeedId,
    string TargetFeedSlug,
    string TargetFeedDisplayName,
    FeedType TargetFeedType,
    int Priority,
    int PackageCount,
    int PublishedVersionCount);

public sealed record FeedTopologyNodeDto(
    Guid Id,
    string Slug,
    string DisplayName,
    FeedType FeedType,
    int PackageCount,
    int PublishedVersionCount);

public sealed record FeedTopologyEdgeDto(
    string SourceSlug,
    string TargetSlug,
    int Priority);

public sealed record FeedTopologyDto(
    IReadOnlyList<FeedTopologyNodeDto> Nodes,
    IReadOnlyList<FeedTopologyEdgeDto> Edges);

public sealed class VirtualFeedService(
    AppDbContext db,
    HybridCache cache,
    TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<VirtualFeedMemberDto>> GetMembersAsync(
        string virtualFeedSlug,
        HashSet<Guid>? readableFeedIds = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = virtualFeedSlug.Trim().ToLowerInvariant();
        var feed = await db.Feeds
                       .AsNoTracking()
                       .FirstOrDefaultAsync(f => f.Slug == normalized, cancellationToken)
                   ?? throw new KeyNotFoundException($"Feed '{normalized}' was not found.");

        if (feed.FeedType != FeedType.Virtual)
            throw new InvalidOperationException($"Feed '{normalized}' is not a Virtual feed.");

        var query = db.VirtualFeedMembers
            .AsNoTracking()
            .Where(m => m.VirtualFeedId == feed.Id);

        if (readableFeedIds is not null)
            query = query.Where(m => readableFeedIds.Contains(m.TargetFeedId));

        return await query
            .OrderBy(m => m.Priority)
            .Select(m => new VirtualFeedMemberDto(
                m.TargetFeedId,
                m.TargetFeed.Slug,
                m.TargetFeed.DisplayName,
                m.TargetFeed.FeedType,
                m.Priority,
                m.TargetFeed.Packages.Count,
                m.TargetFeed.Packages.SelectMany(p => p.Versions)
                    .Count(v => v.Status == PackageVersionStatus.Published)))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Feed>> GetAttachedMemberFeedsAsync(
        Guid virtualFeedId,
        CancellationToken cancellationToken = default) =>
        await db.VirtualFeedMembers
            .AsNoTracking()
            .Where(m => m.VirtualFeedId == virtualFeedId)
            .OrderBy(m => m.Priority)
            .Select(m => m.TargetFeed)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Feed>> ResolveTargetFeedsAsync(
        IReadOnlyList<string> orderedTargetSlugs,
        CancellationToken cancellationToken = default)
    {
        var cleanedSlugs = orderedTargetSlugs
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (cleanedSlugs.Length == 0)
            return [];

        return await db.Feeds
            .AsNoTracking()
            .Where(f => cleanedSlugs.Contains(f.Slug))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<VirtualFeedMemberDto>> SetMembersAsync(
        string virtualFeedSlug,
        IReadOnlyList<string> orderedTargetSlugs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedTargetSlugs);

        var normalized = virtualFeedSlug.Trim().ToLowerInvariant();
        var virtualFeed = await db.Feeds
                              .Include(f => f.VirtualMembers)
                              .ThenInclude(m => m.TargetFeed)
                              .OrderBy(f => f.Id)
                              .FirstOrDefaultAsync(f => f.Slug == normalized, cancellationToken)
                          ?? throw new KeyNotFoundException($"Feed '{normalized}' was not found.");

        if (virtualFeed.FeedType != FeedType.Virtual)
            throw new InvalidOperationException($"Feed '{normalized}' is not a Virtual feed.");

        var cleanedSlugs = orderedTargetSlugs
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .ToArray();

        if (cleanedSlugs.Length != cleanedSlugs.Distinct(StringComparer.Ordinal).Count())
            throw new ArgumentException("Target feed list contains duplicate feed slugs.");

        if (cleanedSlugs.Contains(normalized, StringComparer.Ordinal))
            throw new ArgumentException("A Virtual feed cannot include itself as a member.");

        var targetFeeds = cleanedSlugs.Length > 0
            ? await db.Feeds
                .AsNoTracking()
                .Where(f => cleanedSlugs.Contains(f.Slug))
                .ToDictionaryAsync(f => f.Slug, StringComparer.Ordinal, cancellationToken)
            : new Dictionary<string, Feed>(StringComparer.Ordinal);

        var missing = cleanedSlugs.Where(s => !targetFeeds.ContainsKey(s)).ToArray();
        if (missing.Length > 0)
            throw new KeyNotFoundException($"Target feed(s) not found: {string.Join(", ", missing)}.");

        var nestedVirtual = cleanedSlugs
            .Where(s => targetFeeds[s].FeedType == FeedType.Virtual)
            .ToArray();
        if (nestedVirtual.Length > 0)
        {
            throw new InvalidOperationException(
                $"Virtual feeds cannot aggregate other Virtual feeds (prevents cycles): {string.Join(", ", nestedVirtual)}.");
        }

        var affectedSlugs = new HashSet<string>(StringComparer.Ordinal) { normalized };
        affectedSlugs.UnionWith(virtualFeed.VirtualMembers.Select(m => m.TargetFeed.Slug));
        affectedSlugs.UnionWith(cleanedSlugs);

        // Diff tracked VirtualFeedMembers in place to avoid EF Core duplicate composite-key tracking conflicts.
        var desiredByTargetId = new Dictionary<Guid, int>(cleanedSlugs.Length);
        for (var i = 0; i < cleanedSlugs.Length; i++)
            desiredByTargetId[targetFeeds[cleanedSlugs[i]].Id] = i + 1;

        var existingByTargetId = virtualFeed.VirtualMembers.ToDictionary(m => m.TargetFeedId);

        var toRemove = virtualFeed.VirtualMembers
            .Where(m => !desiredByTargetId.ContainsKey(m.TargetFeedId))
            .ToArray();
        if (toRemove.Length > 0)
            db.VirtualFeedMembers.RemoveRange(toRemove);

        foreach (var (targetId, priority) in desiredByTargetId)
        {
            if (existingByTargetId.TryGetValue(targetId, out var existing))
            {
                existing.Priority = priority;
            }
            else
            {
                db.VirtualFeedMembers.Add(new VirtualFeedMember
                {
                    VirtualFeedId = virtualFeed.Id,
                    TargetFeedId = targetId,
                    Priority = priority,
                });
            }
        }

        virtualFeed.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        foreach (var slug in affectedSlugs)
            await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(slug), cancellationToken);

        return await GetMembersAsync(normalized, cancellationToken: cancellationToken);
    }

    public async Task<FeedTopologyDto> GetTopologyAsync(
        HashSet<Guid> readableFeedIds,
        CancellationToken cancellationToken = default)
    {
        if (readableFeedIds.Count == 0)
            return new FeedTopologyDto([], []);

        var nodes = await db.Feeds
            .AsNoTracking()
            .Where(f => readableFeedIds.Contains(f.Id))
            .OrderBy(f => f.FeedType)
            .ThenBy(f => f.Slug)
            .Select(f => new FeedTopologyNodeDto(
                f.Id,
                f.Slug,
                f.DisplayName,
                f.FeedType,
                f.Packages.Count,
                f.Packages.SelectMany(p => p.Versions).Count(v => v.Status == PackageVersionStatus.Published)))
            .ToListAsync(cancellationToken);

        var edges = await db.VirtualFeedMembers
            .AsNoTracking()
            .Where(m => readableFeedIds.Contains(m.VirtualFeedId) && readableFeedIds.Contains(m.TargetFeedId))
            .OrderBy(m => m.VirtualFeed.Slug)
            .ThenBy(m => m.Priority)
            .Select(m => new FeedTopologyEdgeDto(
                m.VirtualFeed.Slug,
                m.TargetFeed.Slug,
                m.Priority))
            .ToListAsync(cancellationToken);

        if (edges.Count > 0)
            nodes = await EnrichVirtualTopologyNodesAsync(nodes, edges, cancellationToken);

        return new FeedTopologyDto(nodes, edges);
    }

    private async Task<List<FeedTopologyNodeDto>> EnrichVirtualTopologyNodesAsync(
        List<FeedTopologyNodeDto> nodes,
        List<FeedTopologyEdgeDto> edges,
        CancellationToken cancellationToken)
    {
        var membersByVirtual = edges
            .GroupBy(e => e.SourceSlug, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(e => e.Priority).Select(e => e.TargetSlug).ToArray(),
                StringComparer.Ordinal);

        var nodeBySlug = nodes.ToDictionary(n => n.Slug, StringComparer.Ordinal);
        var targetFeedIds = edges
            .Select(e => nodeBySlug.GetValueOrDefault(e.TargetSlug)?.Id)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();

        if (targetFeedIds.Length == 0)
            return nodes;

        var pkgStats = await db.Packages
            .AsNoTracking()
            .Where(p => targetFeedIds.Contains(p.FeedId) &&
                        p.Versions.Any(v =>
                            v.Status == PackageVersionStatus.Published ||
                            v.Status == PackageVersionStatus.Quarantined))
            .Select(p => new FeedPackageStat(
                p.FeedId,
                p.PackageIdentifier,
                p.Versions.Count(v => v.Status == PackageVersionStatus.Published)))
            .ToListAsync(cancellationToken);

        var byFeedId = pkgStats.GroupBy(p => p.FeedId).ToDictionary(g => g.Key, g => g.ToArray());

        return nodes
            .Select(n => n.FeedType == FeedType.Virtual && membersByVirtual.TryGetValue(n.Slug, out var targets)
                ? AggregateVirtualNodeCounts(n, targets, nodeBySlug, byFeedId)
                : n)
            .ToList();
    }

    private static FeedTopologyNodeDto AggregateVirtualNodeCounts(
        FeedTopologyNodeDto node,
        string[] targetSlugs,
        Dictionary<string, FeedTopologyNodeDto> nodeBySlug,
        Dictionary<Guid, FeedPackageStat[]> byFeedId)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visiblePackages = 0;
        var pubCount = 0;

        foreach (var targetSlug in targetSlugs)
        {
            if (!nodeBySlug.TryGetValue(targetSlug, out var targetNode) ||
                !byFeedId.TryGetValue(targetNode.Id, out var targetPackages))
            {
                continue;
            }

            foreach (var pkg in targetPackages.Where(p => seenIds.Add(p.PackageIdentifier)))
            {
                if (pkg.PublishedCount > 0)
                {
                    visiblePackages++;
                    pubCount += pkg.PublishedCount;
                }
            }
        }

        return node with { PackageCount = visiblePackages, PublishedVersionCount = pubCount };
    }

    private sealed record FeedPackageStat(Guid FeedId, string PackageIdentifier, int PublishedCount);
}
