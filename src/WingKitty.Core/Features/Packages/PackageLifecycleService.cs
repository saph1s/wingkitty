using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Storage;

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
        var entity = await db.PackageVersions
                         .Include(v => v.Package)
                         .OrderBy(v => v.Id)
                         .FirstOrDefaultAsync(
                             v => v.Package.FeedId == feed.Id &&
                                  v.Package.PackageIdentifier == trimmedId &&
                                  v.Version == command.Version,
                             cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"Package version '{command.PackageIdentifier}@{command.Version}' was not found.");

        if (entity.Status == targetStatus)
        {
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

        if (targetStatus == PackageVersionStatus.Published)
        {
            if (feed.RequireFourEyesApproval && entity.CreatedByUserId == command.ActorUserId)
            {
                throw new InvalidOperationException(
                    "4-Eyes approval policy requires a different reviewer than the publisher.");
            }

            entity.Status = PackageVersionStatus.Published;
            entity.QuarantineReason = null;
            entity.PublishedAt ??= now;

            db.VersionApprovals.Add(new VersionApproval
            {
                PackageVersionId = entity.Id,
                ReviewerUserId = command.ActorUserId,
                Decision = ApprovalDecision.Approved,
                Comment = command.Comment?.Trim(),
                CreatedAt = now,
            });
        }
        else if (targetStatus == PackageVersionStatus.Quarantined)
        {
            if (string.IsNullOrWhiteSpace(command.Comment))
                throw new ArgumentException("A reason is required when quarantining a package version.");

            entity.Status = PackageVersionStatus.Quarantined;
            entity.QuarantineReason = command.Comment.Trim();

            db.VersionApprovals.Add(new VersionApproval
            {
                PackageVersionId = entity.Id,
                ReviewerUserId = command.ActorUserId,
                Decision = ApprovalDecision.Quarantined,
                Comment = command.Comment.Trim(),
                CreatedAt = now,
            });
        }
        else
        {
            if (entity.Status == PackageVersionStatus.Published &&
                targetStatus is PackageVersionStatus.Draft or PackageVersionStatus.PendingApproval)
            {
                throw new InvalidOperationException(
                    "Published versions cannot revert to Draft or PendingApproval. Quarantine the version instead.");
            }

            entity.Status = targetStatus;
            if (entity.QuarantineReason is not null)
                entity.QuarantineReason = null;
        }

        entity.Package.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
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
        var entity = await db.PackageVersions
                         .Include(v => v.Package)
                         .Include(v => v.Installers)
                         .OrderBy(v => v.Id)
                         .FirstOrDefaultAsync(
                             v => v.Package.FeedId == feed.Id &&
                                  v.Package.PackageIdentifier == trimmedId &&
                                  v.Version == version,
                             cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"Package version '{packageIdentifier}@{version}' was not found.");

        if (entity.IsPinned)
            throw new InvalidOperationException($"Version '{version}' is pinned and cannot be deleted until unpinned.");

        var blobHashes = entity.Installers
            .Where(i => !string.IsNullOrWhiteSpace(i.BlobSha256))
            .Select(i => i.BlobSha256!)
            .ToArray();

        var pkgId = entity.Package.PackageIdentifier;
        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        db.PackageVersions.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var sha in blobHashes)
            await blobRegistry.DecrementRefCountAsync(sha, cancellationToken);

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
        var pkg = await db.Packages
                      .Include(p => p.Versions)
                      .ThenInclude(v => v.Installers)
                      .OrderBy(p => p.Id)
                      .FirstOrDefaultAsync(
                          p => p.FeedId == feed.Id && p.PackageIdentifier == trimmedId,
                          cancellationToken)
                  ?? throw new KeyNotFoundException($"Package '{packageIdentifier}' was not found.");

        if (pkg.Versions.Any(v => v.IsPinned))
        {
            throw new InvalidOperationException(
                $"Package '{pkg.PackageIdentifier}' contains pinned version(s) and cannot be deleted.");
        }

        var blobHashes = pkg.Versions
            .SelectMany(v => v.Installers)
            .Where(i => !string.IsNullOrWhiteSpace(i.BlobSha256))
            .Select(i => i.BlobSha256!)
            .ToArray();

        var pkgId = pkg.PackageIdentifier;
        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        db.Packages.Remove(pkg);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var sha in blobHashes)
            await blobRegistry.DecrementRefCountAsync(sha, cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await InvalidateCachesAsync(feed.Slug, pkgId, cancellationToken);
    }

    private async Task InvalidateCachesAsync(string feedSlug, string packageId, CancellationToken cancellationToken)
    {
        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(feedSlug), cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.Package(feedSlug, packageId), cancellationToken);
    }
}
