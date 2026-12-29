using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Uploads;
using WingKitty.Core.Storage;

namespace WingKitty.Core.Features.Packages;

public sealed record PromoteVersionCommand(
    string PackageIdentifier,
    string Version,
    string? Comment,
    Guid? ActorUserId,
    bool CanPublishDirectly);

public sealed class PackagePromotionService(
    AppDbContext db,
    PackageQueryService queryService,
    BlobRegistryService blobRegistry,
    BlobAnalysisService blobAnalysisService,
    HybridCache cache,
    TimeProvider timeProvider)
{
    public async Task<PackageVersionDetailDto> PromoteVersionAsync(
        Feed sourceFeed,
        Feed targetFeed,
        PromoteVersionCommand command,
        CancellationToken cancellationToken = default)
    {
        if (sourceFeed.Id == targetFeed.Id)
            throw new ArgumentException("Source and target feeds must be different.");

        if (sourceFeed.FeedType == FeedType.Virtual)
        {
            throw new InvalidOperationException(
                "Cannot promote directly from a Virtual feed. Promote from its source feed instead.");
        }

        if (targetFeed.FeedType == FeedType.Virtual)
            throw new InvalidOperationException("Cannot promote packages into a Virtual feed.");

        var trimmedId = command.PackageIdentifier.Trim();
        var trimmedVersion = command.Version.Trim();

        var sourceVersion = await db.PackageVersions
                                .AsNoTracking()
                                .Include(v => v.Package)
                                .Include(v => v.Installers)
                                .OrderBy(v => v.Id)
                                .FirstOrDefaultAsync(
                                    v => v.Package.FeedId == sourceFeed.Id &&
                                         v.Package.PackageIdentifier == trimmedId &&
                                         v.Version == trimmedVersion,
                                    cancellationToken)
                            ?? throw new KeyNotFoundException(
                                $"Package version '{trimmedId}@{trimmedVersion}' was not found in feed '{sourceFeed.Slug}'.");

        if (sourceVersion.Status != PackageVersionStatus.Published)
        {
            throw new InvalidOperationException(
                $"Only Published versions can be promoted. '{trimmedId}@{trimmedVersion}' is currently '{sourceVersion.Status}'.");
        }

        var now = timeProvider.GetUtcNow();
        var resolvedAuthenticode =
            await ValidateTargetAuthenticodeAsync(sourceFeed, targetFeed, sourceVersion, now, cancellationToken);

        var targetStatus = targetFeed.RequireFourEyesApproval || !command.CanPublishDirectly
            ? PackageVersionStatus.PendingApproval
            : PackageVersionStatus.Published;

        var referencedBlobs = new List<string>();
        var targetPackage = await ResolveOrCreateTargetPackageAsync(
            targetFeed, sourceVersion, targetStatus, now, referencedBlobs, cancellationToken);

        var clonedInstallers = CloneInstallers(sourceVersion.Installers, resolvedAuthenticode, referencedBlobs);

        // Preserve original author provenance when promoted via CI token (ActorUserId == null) so
        // the original publisher cannot bypass 4-Eyes approval in the target feed.
        var createdByUserId = command.ActorUserId ?? sourceVersion.CreatedByUserId;

        var targetVersion = new PackageVersion
        {
            Package = targetPackage,
            Version = sourceVersion.Version,
            NormalizedVersion = sourceVersion.NormalizedVersion,
            Channel = sourceVersion.Channel,
            Status = targetStatus,
            DefaultLocale = sourceVersion.DefaultLocale,
            ManifestJson = sourceVersion.ManifestJson,
            SearchText = sourceVersion.SearchText,
            Tags = [.. sourceVersion.Tags],
            Monikers = [.. sourceVersion.Monikers],
            Commands = [.. sourceVersion.Commands],
            CreatedByUserId = createdByUserId,
            CreatedAt = now,
            PublishedAt = targetStatus == PackageVersionStatus.Published ? now : null,
            Installers = clonedInstallers,
        };

        var promotionNote = string.IsNullOrWhiteSpace(command.Comment)
            ? $"Promoted from '{sourceFeed.Slug}'."
            : $"Promoted from '{sourceFeed.Slug}': {command.Comment.Trim()}";

        if (command.ActorUserId.HasValue)
        {
            targetVersion.Approvals.Add(new VersionApproval
            {
                ReviewerUserId = command.ActorUserId.Value,
                Decision = ApprovalDecision.Promoted,
                Comment = promotionNote,
                CreatedAt = now,
            });
        }

        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        db.PackageVersions.Add(targetVersion);
        await db.SaveChangesAsync(cancellationToken);

        await blobRegistry.IncrementRefCountsAsync(referencedBlobs, cancellationToken);
        await blobRegistry.AssociateWithFeedAsync(targetFeed.Id, referencedBlobs, cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(targetFeed.Slug), cancellationToken);
        await cache.RemoveByTagAsync(
            WingKittyCacheTags.Package(targetFeed.Slug, targetPackage.PackageIdentifier),
            cancellationToken);

        return (await queryService.GetVersionDetailAsync(
            targetFeed.Id,
            targetPackage.PackageIdentifier,
            targetVersion.Version,
            includeUnpublished: true,
            cancellationToken))!;
    }

    private async Task<Dictionary<Guid, InstallerAuthenticodeRecord?>> ValidateTargetAuthenticodeAsync(
        Feed sourceFeed,
        Feed targetFeed,
        PackageVersion sourceVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<Guid, InstallerAuthenticodeRecord?>();
        foreach (var inst in sourceVersion.Installers)
        {
            var auth = inst.Authenticode;
            if (auth is null && !string.IsNullOrWhiteSpace(inst.BlobSha256))
            {
                var analyzed = await blobAnalysisService.AnalyzeBlobAsync(
                    inst.BlobSha256,
                    persistIconBlob: false,
                    requiredFeedId: sourceFeed.Id,
                    cancellationToken: cancellationToken);
                auth = analyzed.Authenticode;
            }

            AuthenticodePolicyValidator.ValidateForFeed(targetFeed, inst.BlobSha256, auth, inst.InstallerIdentifier,
                now);
            resolved[inst.Id] = auth;
        }

        return resolved;
    }

    private async Task<Package> ResolveOrCreateTargetPackageAsync(
        Feed targetFeed,
        PackageVersion sourceVersion,
        PackageVersionStatus targetStatus,
        DateTimeOffset now,
        List<string> referencedBlobs,
        CancellationToken cancellationToken)
    {
        var targetPackage = await db.Packages.FirstOrDefaultAsync(
            p => p.FeedId == targetFeed.Id && p.PackageIdentifier == sourceVersion.Package.PackageIdentifier,
            cancellationToken);

        if (targetPackage is null)
        {
            targetPackage = new Package
            {
                FeedId = targetFeed.Id,
                PackageIdentifier = sourceVersion.Package.PackageIdentifier,
                DefaultName = sourceVersion.Package.DefaultName,
                DefaultPublisher = sourceVersion.Package.DefaultPublisher,
                IconBlobSha256 = sourceVersion.Package.IconBlobSha256,
                UpstreamKind = sourceVersion.Package.UpstreamKind,
                UpstreamRef = sourceVersion.Package.UpstreamRef,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Packages.Add(targetPackage);

            if (!string.IsNullOrWhiteSpace(targetPackage.IconBlobSha256))
                referencedBlobs.Add(targetPackage.IconBlobSha256);

            return targetPackage;
        }

        var duplicate = await db.PackageVersions.AnyAsync(
            v => v.PackageId == targetPackage.Id && v.Version == sourceVersion.Version,
            cancellationToken);
        if (duplicate)
        {
            throw new InvalidOperationException(
                $"Version '{sourceVersion.Version}' of '{sourceVersion.Package.PackageIdentifier}' already exists in target feed '{targetFeed.Slug}'.");
        }

        // Only overwrite live Package metadata when the promoted version is immediately Published.
        if (targetStatus == PackageVersionStatus.Published)
        {
            targetPackage.DefaultName = sourceVersion.Package.DefaultName;
            targetPackage.DefaultPublisher = sourceVersion.Package.DefaultPublisher;
            if (string.IsNullOrWhiteSpace(targetPackage.IconBlobSha256) &&
                !string.IsNullOrWhiteSpace(sourceVersion.Package.IconBlobSha256))
            {
                targetPackage.IconBlobSha256 = sourceVersion.Package.IconBlobSha256;
                referencedBlobs.Add(sourceVersion.Package.IconBlobSha256);
            }

            targetPackage.UpdatedAt = now;
        }

        return targetPackage;
    }

    private static List<Installer> CloneInstallers(
        ICollection<Installer> sourceInstallers,
        Dictionary<Guid, InstallerAuthenticodeRecord?> resolvedAuthenticode,
        List<string> referencedBlobs)
    {
        var cloned = new List<Installer>(sourceInstallers.Count);
        foreach (var inst in sourceInstallers)
        {
            if (!string.IsNullOrWhiteSpace(inst.BlobSha256))
                referencedBlobs.Add(inst.BlobSha256);

            cloned.Add(new Installer
            {
                InstallerIdentifier = inst.InstallerIdentifier,
                Architecture = inst.Architecture,
                InstallerType = inst.InstallerType,
                NestedInstallerType = inst.NestedInstallerType,
                Scope = inst.Scope,
                InstallerLocale = inst.InstallerLocale,
                ExternalUrl = inst.ExternalUrl,
                BlobSha256 = inst.BlobSha256,
                InstallerSha256 = inst.InstallerSha256,
                SignatureSha256 = inst.SignatureSha256,
                ProductCode = inst.ProductCode,
                UpgradeCode = inst.UpgradeCode,
                PackageFamilyName = inst.PackageFamilyName,
                ArpEntries = inst.ArpEntries?.Select(a => new InstallerArpEntryRecord
                {
                    DisplayName = a.DisplayName,
                    Publisher = a.Publisher,
                    DisplayVersion = a.DisplayVersion,
                    ProductCode = a.ProductCode,
                    UpgradeCode = a.UpgradeCode,
                    InstallerType = a.InstallerType,
                }).ToList(),
                ExpectedReturnCodes = inst.ExpectedReturnCodes?.Select(e => new InstallerExpectedReturnCodeRecord
                {
                    InstallerReturnCode = e.InstallerReturnCode,
                    ReturnResponse = e.ReturnResponse,
                    ReturnResponseUrl = e.ReturnResponseUrl,
                }).ToList(),
                Switches = inst.Switches is null
                    ? null
                    : new InstallerSwitchesRecord
                    {
                        Silent = inst.Switches.Silent,
                        SilentWithProgress = inst.Switches.SilentWithProgress,
                        Interactive = inst.Switches.Interactive,
                        InstallLocation = inst.Switches.InstallLocation,
                        Log = inst.Switches.Log,
                        Upgrade = inst.Switches.Upgrade,
                        Custom = inst.Switches.Custom,
                        Repair = inst.Switches.Repair,
                    },
                DependenciesJson = inst.DependenciesJson,
                Authenticode = resolvedAuthenticode.GetValueOrDefault(inst.Id),
                ScanStatus = inst.ScanStatus,
                LinkHealthStatus = inst.LinkHealthStatus,
                LastCheckedAt = inst.LastCheckedAt,
            });
        }

        return cloned;
    }
}
