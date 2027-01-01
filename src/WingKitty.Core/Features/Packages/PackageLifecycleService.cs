using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Storage;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;

namespace WingKitty.Core.Features.Packages;

public sealed class PackageLifecycleService(
    AppDbContext db,
    PackageQueryService queryService,
    BlobRegistryService blobRegistry,
    HybridCache cache,
    TimeProvider timeProvider)
{
    public async Task<PackageVersionDetailDto> ChangeVersionStatusAsync(
        Feed feed,
        ChangeVersionStatusCommand command,
        CancellationToken cancellationToken = default)
    {
        var targetStatus = command.TargetStatus;
        if (!Enum.IsDefined(targetStatus))
            throw new ArgumentException($"Unknown target status '{targetStatus}'.");

        var trimmedId = command.PackageIdentifier.Trim();
        var trimmedVersion = command.Version.Trim();
        var isRelational = db.Database.IsRelational();
        var ownsTx = isRelational && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
            await LockPackageVersionRowAsync(feed.Id, trimmedId, trimmedVersion, cancellationToken);

        var entity = await db.PackageVersions
                         .Include(v => v.Package)
                         .Include(v => v.Installers)
                         .OrderBy(v => v.Id)
                         .FirstOrDefaultAsync(
                             v => v.Package.FeedId == feed.Id &&
                                  v.Package.PackageIdentifier == trimmedId &&
                                  v.Version == trimmedVersion,
                             cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"Package version '{command.PackageIdentifier}@{command.Version}' was not found.");

        if (entity.Status == targetStatus)
        {
            if (tx is not null)
                await tx.CommitAsync(cancellationToken);

            return (await queryService.GetVersionDetailAsync(
                feed.Id, entity.Package.PackageIdentifier, entity.Version, includeUnpublished: true,
                cancellationToken))!;
        }

        if (entity.Status == PackageVersionStatus.Quarantined && !command.CanQuarantine)
        {
            throw new UnauthorizedAccessException(
                "Removing a package version from quarantine requires 'package.quarantine' permission.");
        }

        var now = timeProvider.GetUtcNow();
        ApplyStatusTransition(feed, entity, command, targetStatus, now);

        entity.Package.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await InvalidateCachesAsync(feed.Slug, entity.Package.PackageIdentifier, cancellationToken);

        return (await queryService.GetVersionDetailAsync(
            feed.Id, entity.Package.PackageIdentifier, entity.Version, includeUnpublished: true, cancellationToken))!;
    }

    public async Task DeleteVersionAsync(
        Feed feed,
        string packageIdentifier,
        string version,
        CancellationToken cancellationToken = default)
    {
        var trimmedId = packageIdentifier.Trim();
        var trimmedVersion = version.Trim();
        var isRelational = db.Database.IsRelational();
        var ownsTx = isRelational && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
            await LockPackageVersionRowAsync(feed.Id, trimmedId, trimmedVersion, cancellationToken);

        var entity = await db.PackageVersions
                         .Include(v => v.Package)
                         .Include(v => v.Installers)
                         .OrderBy(v => v.Id)
                         .FirstOrDefaultAsync(
                             v => v.Package.FeedId == feed.Id &&
                                  v.Package.PackageIdentifier == trimmedId &&
                                  v.Version == trimmedVersion,
                             cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"Package version '{packageIdentifier}@{version}' was not found.");

        if (entity.IsPinned)
        {
            throw new InvalidOperationException(
                $"Version '{trimmedVersion}' is pinned and cannot be deleted until unpinned.");
        }

        if (feed.IsImmutable && WasEverPublished(entity))
        {
            throw new InvalidOperationException(
                $"Feed '{feed.Slug}' is immutable. Published version '{trimmedVersion}' cannot be deleted; quarantine it instead.");
        }

        var blobHashes = entity.Installers
            .Where(i => !string.IsNullOrWhiteSpace(i.BlobSha256))
            .Select(i => i.BlobSha256!)
            .ToArray();

        var pkgId = entity.Package.PackageIdentifier;
        db.PackageVersions.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);

        await blobRegistry.DecrementRefCountsAsync(blobHashes, cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await InvalidateCachesAsync(feed.Slug, pkgId, cancellationToken);
    }

    public async Task DeletePackageAsync(
        Feed feed,
        string packageIdentifier,
        CancellationToken cancellationToken = default)
    {
        var trimmedId = packageIdentifier.Trim();
        var isRelational = db.Database.IsRelational();
        var ownsTx = isRelational && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                 SELECT 1 FROM packages
                 WHERE "FeedId" = {feed.Id} AND "PackageIdentifier" = {trimmedId}
                 FOR UPDATE
                 """,
                cancellationToken);
        }

        var pkg = await db.Packages
                      .OrderBy(p => p.Id)
                      .FirstOrDefaultAsync(
                          p => p.FeedId == feed.Id && p.PackageIdentifier == trimmedId,
                          cancellationToken)
                  ?? throw new KeyNotFoundException($"Package '{packageIdentifier}' was not found.");

        if (isRelational)
        {
            // Lock all child versions so concurrent DeleteVersionAsync calls cannot race blob refcount decrements.
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM package_versions WHERE \"PackageId\" = {pkg.Id} FOR UPDATE",
                cancellationToken);
        }

        var hasPinned = await db.PackageVersions
            .AsNoTracking()
            .AnyAsync(v => v.PackageId == pkg.Id && v.IsPinned, cancellationToken);
        if (hasPinned)
        {
            throw new InvalidOperationException(
                $"Package '{pkg.PackageIdentifier}' contains pinned version(s) and cannot be deleted.");
        }

        if (feed.IsImmutable)
        {
            var hasEverPublished = await db.PackageVersions
                .AsNoTracking()
                .AnyAsync(
                    v => v.PackageId == pkg.Id &&
                         (v.PublishedAt != null ||
                          v.Status == PackageVersionStatus.Published ||
                          v.Status == PackageVersionStatus.Quarantined),
                    cancellationToken);
            if (hasEverPublished)
            {
                throw new InvalidOperationException(
                    $"Feed '{feed.Slug}' is immutable. Packages with published versions cannot be deleted; quarantine them instead.");
            }
        }

        var blobHashes = await db.Installers
            .AsNoTracking()
            .Where(i => i.PackageVersion.PackageId == pkg.Id && i.BlobSha256 != null)
            .Select(i => i.BlobSha256!)
            .ToListAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(pkg.IconBlobSha256))
            blobHashes.Add(pkg.IconBlobSha256);

        var pkgId = pkg.PackageIdentifier;
        db.Packages.Remove(pkg);
        await db.SaveChangesAsync(cancellationToken);

        await blobRegistry.DecrementRefCountsAsync(blobHashes, cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await InvalidateCachesAsync(feed.Slug, pkgId, cancellationToken);
    }

    public async Task<PackageVersionDetailDto> RejectVersionAsync(
        Feed feed,
        string packageIdentifier,
        string version,
        string comment,
        Guid reviewerUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(comment))
            throw new ArgumentException("A rejection reason comment is required.");

        var trimmedId = packageIdentifier.Trim();
        var trimmedVersion = version.Trim();
        var isRelational = db.Database.IsRelational();
        var ownsTx = isRelational && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
            await LockPackageVersionRowAsync(feed.Id, trimmedId, trimmedVersion, cancellationToken);

        var entity = await db.PackageVersions
                         .Include(v => v.Package)
                         .OrderBy(v => v.Id)
                         .FirstOrDefaultAsync(
                             v => v.Package.FeedId == feed.Id &&
                                  v.Package.PackageIdentifier == trimmedId &&
                                  v.Version == trimmedVersion,
                             cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"Package version '{packageIdentifier}@{version}' was not found.");

        if (entity.Status != PackageVersionStatus.PendingApproval)
        {
            throw new InvalidOperationException(
                $"Only PendingApproval versions can be rejected. Current status is '{entity.Status}'.");
        }

        var now = timeProvider.GetUtcNow();
        entity.Status = PackageVersionStatus.Draft;
        entity.Package.UpdatedAt = now;

        db.VersionApprovals.Add(new VersionApproval
        {
            PackageVersionId = entity.Id,
            ReviewerUserId = reviewerUserId,
            Decision = ApprovalDecision.Rejected,
            Comment = comment.Trim(),
            CreatedAt = now,
        });

        await db.SaveChangesAsync(cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await InvalidateCachesAsync(feed.Slug, entity.Package.PackageIdentifier, cancellationToken);

        return (await queryService.GetVersionDetailAsync(
            feed.Id, entity.Package.PackageIdentifier, entity.Version, includeUnpublished: true, cancellationToken))!;
    }

    public async Task<PackageVersionDetailDto> SetVersionPinnedAsync(
        Feed feed,
        string packageIdentifier,
        string version,
        bool isPinned,
        CancellationToken cancellationToken = default)
    {
        var trimmedId = packageIdentifier.Trim();
        var trimmedVersion = version.Trim();
        var entity = await db.PackageVersions
                         .Include(v => v.Package)
                         .OrderBy(v => v.Id)
                         .FirstOrDefaultAsync(
                             v => v.Package.FeedId == feed.Id &&
                                  v.Package.PackageIdentifier == trimmedId &&
                                  v.Version == trimmedVersion,
                             cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"Package version '{packageIdentifier}@{version}' was not found.");

        entity.IsPinned = isPinned;
        entity.Package.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        return (await queryService.GetVersionDetailAsync(
            feed.Id, entity.Package.PackageIdentifier, entity.Version, includeUnpublished: true, cancellationToken))!;
    }

    private void ApplyStatusTransition(
        Feed feed,
        PackageVersion entity,
        ChangeVersionStatusCommand command,
        PackageVersionStatus targetStatus,
        DateTimeOffset now)
    {
        if (targetStatus == PackageVersionStatus.Published)
        {
            TransitionToPublished(feed, entity, command, now);
            return;
        }

        if (targetStatus == PackageVersionStatus.Quarantined)
        {
            TransitionToQuarantined(entity, command, now);
            return;
        }

        var cannotRevert = entity.Status == PackageVersionStatus.Published ||
                           (feed.IsImmutable && WasEverPublished(entity));
        if (cannotRevert && targetStatus is PackageVersionStatus.Draft or PackageVersionStatus.PendingApproval)
        {
            throw new InvalidOperationException(
                "Published versions cannot revert to Draft or PendingApproval. Quarantine the version instead.");
        }

        entity.Status = targetStatus;
        entity.QuarantineReason = null;
    }

    private void TransitionToPublished(
        Feed feed,
        PackageVersion entity,
        ChangeVersionStatusCommand command,
        DateTimeOffset now)
    {
        if (feed.RequireFourEyesApproval && entity.CreatedByUserId == command.ActorUserId)
        {
            throw new InvalidOperationException(
                "4-Eyes approval policy requires a different reviewer than the publisher.");
        }

        foreach (var inst in entity.Installers)
        {
            AuthenticodePolicyValidator.ValidateForFeed(
                feed, inst.BlobSha256, inst.Authenticode, inst.InstallerIdentifier, now);
        }

        entity.Status = PackageVersionStatus.Published;
        entity.QuarantineReason = null;
        entity.PublishedAt ??= now;
        SyncPackageCatalogMetadata(entity);

        db.VersionApprovals.Add(new VersionApproval
        {
            PackageVersionId = entity.Id,
            ReviewerUserId = command.ActorUserId,
            Decision = ApprovalDecision.Approved,
            Comment = command.Comment?.Trim(),
            CreatedAt = now,
        });
    }

    private static void SyncPackageCatalogMetadata(PackageVersion entity)
    {
        // Sync live Package catalog display metadata once a version becomes Published.
        var manifest = WinGetJsonSerializer.Deserialize<ManifestVersion>(entity.ManifestJson);
        if (!string.IsNullOrWhiteSpace(manifest?.DefaultLocale.PackageName))
            entity.Package.DefaultName = manifest.DefaultLocale.PackageName.Trim();
        if (!string.IsNullOrWhiteSpace(manifest?.DefaultLocale.Publisher))
            entity.Package.DefaultPublisher = manifest.DefaultLocale.Publisher.Trim();
    }

    private void TransitionToQuarantined(
        PackageVersion entity,
        ChangeVersionStatusCommand command,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(command.Comment))
            throw new ArgumentException("A reason is required when quarantining a package version.");

        var trimmedReason = command.Comment.Trim();
        entity.Status = PackageVersionStatus.Quarantined;
        entity.QuarantineReason = trimmedReason;

        db.VersionApprovals.Add(new VersionApproval
        {
            PackageVersionId = entity.Id,
            ReviewerUserId = command.ActorUserId,
            Decision = ApprovalDecision.Quarantined,
            Comment = trimmedReason,
            CreatedAt = now,
        });
    }

    private Task<int> LockPackageVersionRowAsync(
        Guid feedId,
        string packageIdentifier,
        string version,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync(
            $"""
             SELECT pv."Id" FROM package_versions pv
             INNER JOIN packages p ON p."Id" = pv."PackageId"
             WHERE p."FeedId" = {feedId}
               AND p."PackageIdentifier" = {packageIdentifier}
               AND pv."Version" = {version}
             FOR UPDATE OF pv
             """,
            cancellationToken);

    internal static bool WasEverPublished(PackageVersion entity) =>
        entity.PublishedAt.HasValue ||
        entity.Status is PackageVersionStatus.Published or PackageVersionStatus.Quarantined;

    private async Task InvalidateCachesAsync(string feedSlug, string packageId, CancellationToken cancellationToken)
    {
        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(feedSlug), cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.Package(feedSlug, packageId), cancellationToken);
    }
}
