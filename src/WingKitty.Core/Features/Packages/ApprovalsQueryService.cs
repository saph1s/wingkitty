using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Rbac;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Versioning;

namespace WingKitty.Core.Features.Packages;

public sealed record VersionApprovalDto(
    Guid Id,
    Guid ReviewerUserId,
    string? ReviewerUsername,
    ApprovalDecision Decision,
    string? Comment,
    DateTimeOffset CreatedAt);

public sealed record PendingApprovalItemDto(
    Guid VersionId,
    Guid FeedId,
    string FeedSlug,
    string FeedDisplayName,
    bool RequireFourEyesApproval,
    string PackageIdentifier,
    string PackageName,
    string Publisher,
    string Version,
    Guid? CreatedByUserId,
    string? CreatedByUsername,
    DateTimeOffset CreatedAt,
    int InstallerCount,
    bool AllInstallersSigned,
    bool AllSignaturesValid);

public sealed record ApprovalReviewDetailDto(
    PendingApprovalItemDto Summary,
    PackageVersionDetailDto PendingVersion,
    string? PreviousPublishedVersion,
    ManifestVersion? PreviousPublishedManifest,
    IReadOnlyList<VersionApprovalDto> History);

public sealed class ApprovalsQueryService(
    AppDbContext db,
    PackageQueryService packageQueryService)
{
    public async Task<IReadOnlyList<PendingApprovalItemDto>> ListPendingApprovalsAsync(
        ApprovalScopeFilter scopes,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (!scopes.HasAnyScope)
            return [];

        var capped = Math.Clamp(limit, 1, 200);
        var query = db.PackageVersions
            .AsNoTracking()
            .Where(v => v.Status == PackageVersionStatus.PendingApproval);

        if (!scopes.HasGlobalApproval)
        {
            var candidateFeedIds = scopes.FullFeedIds
                .Concat(scopes.PrefixScopedFeeds.Keys)
                .Distinct()
                .ToArray();
            query = query.Where(v => candidateFeedIds.Contains(v.Package.FeedId));
        }

        // Fetch a bounded window and enforce package-prefix RBAC for prefix-scoped reviewers.
        var fetchLimit = scopes.PrefixScopedFeeds.Count > 0 && !scopes.HasGlobalApproval
            ? capped * 4
            : capped;

        var rows = await query
            .OrderByDescending(v => v.CreatedAt)
            .ThenBy(v => v.Id)
            .Take(fetchLimit)
            .AsSplitQuery()
            .Select(v => new
            {
                v.Id,
                v.Package.FeedId,
                FeedSlug = v.Package.Feed.Slug,
                FeedDisplayName = v.Package.Feed.DisplayName,
                v.Package.Feed.RequireFourEyesApproval,
                v.Package.PackageIdentifier,
                v.Package.DefaultName,
                v.Package.DefaultPublisher,
                v.Version,
                v.CreatedByUserId,
                v.CreatedAt,
                Installers = v.Installers.Select(i => new { i.Authenticode }).ToList(),
            })
            .ToListAsync(cancellationToken);

        var filtered = rows
            .Where(r =>
                scopes.HasGlobalApproval ||
                scopes.FullFeedIds.Contains(r.FeedId) ||
                (scopes.PrefixScopedFeeds.TryGetValue(r.FeedId, out var prefixes) &&
                 prefixes.Any(p => RbacService.MatchesPackagePrefix(r.PackageIdentifier, p))))
            .Take(capped)
            .ToList();

        var creatorIds = filtered
            .Where(r => r.CreatedByUserId.HasValue)
            .Select(r => r.CreatedByUserId!.Value)
            .Distinct()
            .ToArray();

        var usernames = creatorIds.Length > 0
            ? await db.Users
                .AsNoTracking()
                .Where(u => creatorIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Username, cancellationToken)
            : new Dictionary<Guid, string>();

        return filtered.Select(r => new PendingApprovalItemDto(
            r.Id,
            r.FeedId,
            r.FeedSlug,
            r.FeedDisplayName,
            r.RequireFourEyesApproval,
            r.PackageIdentifier,
            r.DefaultName,
            r.DefaultPublisher,
            r.Version,
            r.CreatedByUserId,
            r.CreatedByUserId.HasValue ? usernames.GetValueOrDefault(r.CreatedByUserId.Value) : null,
            r.CreatedAt,
            r.Installers.Count,
            r.Installers.Count > 0 && r.Installers.All(i => i.Authenticode is { IsSigned: true }),
            r.Installers.Count > 0 &&
            r.Installers.All(i => i.Authenticode is { IsSigned: true, IsCryptographicallyValid: true }))).ToArray();
    }

    public async Task<ApprovalReviewDetailDto?> GetReviewDetailAsync(
        Feed feed,
        string packageIdentifier,
        string version,
        CancellationToken cancellationToken = default)
    {
        var pendingDetail = await packageQueryService.GetVersionDetailAsync(
            feed.Id, packageIdentifier, version, includeUnpublished: true, cancellationToken);
        if (pendingDetail is null)
            return null;

        var trimmedId = packageIdentifier.Trim();
        var pkg = await db.Packages
            .AsNoTracking()
            .Where(p => p.FeedId == feed.Id && p.PackageIdentifier == trimmedId)
            .Select(p => new { p.Id, p.DefaultName, p.DefaultPublisher })
            .FirstOrDefaultAsync(cancellationToken);
        if (pkg is null)
            return null;

        // Only project version identifiers first; fetch ManifestJson for the single latest published version.
        var publishedVersions = await db.PackageVersions
            .AsNoTracking()
            .Where(v => v.PackageId == pkg.Id &&
                        v.Status == PackageVersionStatus.Published &&
                        v.Id != pendingDetail.Id)
            .Select(v => new { v.Id, v.Version })
            .ToListAsync(cancellationToken);

        var previous = publishedVersions
            .OrderByDescending(v => v.Version, WinGetVersionComparer.Instance)
            .FirstOrDefault();

        ManifestVersion? previousManifest = null;
        if (previous is not null)
        {
            var prevJson = await db.PackageVersions
                .AsNoTracking()
                .Where(v => v.Id == previous.Id)
                .Select(v => v.ManifestJson)
                .FirstOrDefaultAsync(cancellationToken);

            if (!string.IsNullOrWhiteSpace(prevJson))
                previousManifest = WinGetJsonSerializer.Deserialize<ManifestVersion>(prevJson);
        }

        var approvals = await db.VersionApprovals
            .AsNoTracking()
            .Where(a => a.PackageVersionId == pendingDetail.Id)
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(cancellationToken);

        var userIds = approvals.Select(a => a.ReviewerUserId).ToHashSet();
        if (pendingDetail.CreatedByUserId.HasValue)
            userIds.Add(pendingDetail.CreatedByUserId.Value);

        var usernames = userIds.Count > 0
            ? await db.Users
                .AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Username, cancellationToken)
            : new Dictionary<Guid, string>();

        var summary = new PendingApprovalItemDto(
            pendingDetail.Id,
            feed.Id,
            feed.Slug,
            feed.DisplayName,
            feed.RequireFourEyesApproval,
            pendingDetail.PackageIdentifier,
            pkg.DefaultName,
            pkg.DefaultPublisher,
            pendingDetail.Version,
            pendingDetail.CreatedByUserId,
            pendingDetail.CreatedByUserId.HasValue
                ? usernames.GetValueOrDefault(pendingDetail.CreatedByUserId.Value)
                : null,
            pendingDetail.CreatedAt,
            pendingDetail.Installers.Count,
            pendingDetail.Installers.Count > 0 &&
            pendingDetail.Installers.All(i => i.Authenticode is { IsSigned: true }),
            pendingDetail.Installers.Count > 0 &&
            pendingDetail.Installers.All(i => i.Authenticode is { IsSigned: true, IsCryptographicallyValid: true }));

        var history = approvals.Select(a => new VersionApprovalDto(
            a.Id,
            a.ReviewerUserId,
            usernames.GetValueOrDefault(a.ReviewerUserId),
            a.Decision,
            a.Comment,
            a.CreatedAt)).ToArray();

        return new ApprovalReviewDetailDto(
            summary,
            pendingDetail,
            previous?.Version,
            previousManifest,
            history);
    }
}
