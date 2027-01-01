using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Storage;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;

namespace WingKitty.Core.Features.Overlays;

public sealed class CorporateOverlayService(
    AppDbContext db,
    PackageQueryService queryService,
    BlobRegistryService blobRegistry,
    HybridCache cache,
    TimeProvider timeProvider)
{
    public async Task<CorporateOverlayDto> GetAsync(
        Feed feed,
        string packageIdentifier,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        var package = await RequirePackageAsync(feed, packageIdentifier, track: false, cancellationToken);
        return ToDto(feed, package);
    }

    public async Task<CorporateOverlayDto> SaveAsync(
        Feed feed,
        string packageIdentifier,
        CorporateOverlaySpec spec,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        var package = await RequirePackageAsync(feed, packageIdentifier, track: true, cancellationToken);
        package.CorporateOverlayJson = CorporateOverlayEngine.SerializeJson(spec);
        package.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        return ToDto(feed, package);
    }

    public async Task DeleteAsync(
        Feed feed,
        string packageIdentifier,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        var package = await RequirePackageAsync(feed, packageIdentifier, track: true, cancellationToken);
        if (package.CorporateOverlayJson is null)
            return;

        package.CorporateOverlayJson = null;
        package.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<CorporateOverlayPreviewResult> PreviewAsync(
        Feed feed,
        string packageIdentifier,
        string? version,
        CorporateOverlaySpec? candidateOverlay,
        bool includeUnpublished,
        CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        var trimmedId = packageIdentifier.Trim();
        var package = await db.Packages
                          .AsNoTracking()
                          .FirstOrDefaultAsync(
                              p => p.FeedId == feed.Id && p.PackageIdentifier == trimmedId,
                              cancellationToken)
                      ?? throw new KeyNotFoundException(
                          $"Package '{packageIdentifier}' was not found in feed '{feed.Slug}'.");

        var targetVersion = await ResolveTargetVersionAsync(
            package, version, includeUnpublished, cancellationToken);
        var originalManifest = JsonSerializer.Deserialize<ManifestVersion>(
                                   targetVersion.ManifestJson, WinGetJsonSerializer.Options)
                               ?? throw new InvalidOperationException(
                                   $"Stored manifest for '{package.PackageIdentifier}@{targetVersion.Version}' could not be parsed.");

        var effectiveOverlay = candidateOverlay is not null
            ? CorporateOverlayEngine.NormalizeAndValidate(candidateOverlay)
            : CorporateOverlayEngine.ParseJson(package.CorporateOverlayJson);

        var applied = CorporateOverlayEngine.Apply(originalManifest, effectiveOverlay);
        return new CorporateOverlayPreviewResult(
            package.PackageIdentifier,
            targetVersion.Version,
            originalManifest,
            applied.Manifest,
            applied.OriginalInstallerCount,
            applied.RemovedInstallerCount,
            applied.AppliedRules);
    }

    public async Task<PackageVersionDetailDto> ReapplyToVersionAsync(
        Feed feed,
        string packageIdentifier,
        string version,
        Func<PackageVersionStatus, CancellationToken, Task<bool>>? authorizeStatusAsync = null,
        CancellationToken cancellationToken = default)
    {
        var (detail, _, _) = await ReapplyToVersionWithReportAsync(
            feed, packageIdentifier, version, authorizeStatusAsync, cancellationToken);
        return detail;
    }

    public async Task<(PackageVersionDetailDto Version, int RemovedInstallerCount, IReadOnlyList<string> AppliedRules)>
        ReapplyToVersionWithReportAsync(
            Feed feed,
            string packageIdentifier,
            string version,
            Func<PackageVersionStatus, CancellationToken, Task<bool>>? authorizeStatusAsync = null,
            CancellationToken cancellationToken = default)
    {
        EnsureNotVirtual(feed);
        var trimmedId = packageIdentifier.Trim();
        var trimmedVersion = version.Trim();
        var versionLower = trimmedVersion.ToLowerInvariant();

        var isRelational = db.Database.IsRelational();
        var ownsTx = isRelational && db.Database.CurrentTransaction is null;
        await using var tx = ownsTx
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (isRelational)
        {
            // Lock parent package BEFORE child version to match DeletePackageAsync and avoid 40P01 deadlocks.
            await db.Database.ExecuteSqlAsync(
                $"""
                 SELECT p."Id" FROM packages p
                 WHERE p."FeedId" = {feed.Id}
                   AND p."PackageIdentifier" = {trimmedId}
                 FOR UPDATE OF p
                 """,
                cancellationToken);

            await db.Database.ExecuteSqlAsync(
                $"""
                 SELECT pv."Id" FROM package_versions pv
                 INNER JOIN packages p ON p."Id" = pv."PackageId"
                 WHERE p."FeedId" = {feed.Id}
                   AND p."PackageIdentifier" = {trimmedId}
                   AND LOWER(pv."Version") = {versionLower}
                 FOR UPDATE OF pv
                 """,
                cancellationToken);
        }

        var package = await db.Packages
                          .FirstOrDefaultAsync(
                              p => p.FeedId == feed.Id && p.PackageIdentifier == trimmedId,
                              cancellationToken)
                      ?? throw new KeyNotFoundException(
                          $"Package '{packageIdentifier}' was not found in feed '{feed.Slug}'.");

        var candidates = await db.PackageVersions
            .AsNoTracking()
            .Where(v => v.PackageId == package.Id)
            .Select(v => new { v.Id, v.Version })
            .ToListAsync(cancellationToken);

        var matched = candidates.FirstOrDefault(
                          v => string.Equals(v.Version, trimmedVersion, StringComparison.OrdinalIgnoreCase))
                      ?? throw new KeyNotFoundException(
                          $"Package version '{package.PackageIdentifier}@{version}' was not found in feed '{feed.Slug}'.");

        var target = await db.PackageVersions
                         .Include(v => v.Installers)
                         .FirstOrDefaultAsync(v => v.Id == matched.Id, cancellationToken)
                     ?? throw new KeyNotFoundException(
                         $"Package version '{package.PackageIdentifier}@{version}' was not found in feed '{feed.Slug}'.");

        if (authorizeStatusAsync is not null && !await authorizeStatusAsync(target.Status, cancellationToken))
        {
            var requiredPermission = target.Status switch
            {
                PackageVersionStatus.Quarantined => "package.quarantine",
                PackageVersionStatus.Published => feed.RequireFourEyesApproval ? "package.approve" : "package.publish",
                PackageVersionStatus.PendingApproval => "package.upload / package.publish / package.approve",
                _ => "package.upload / package.publish",
            };
            throw new UnauthorizedAccessException(
                $"Reapplying an overlay to a {target.Status} version requires '{requiredPermission}' permission.");
        }

        if (feed.IsImmutable && PackageLifecycleService.WasEverPublished(target))
        {
            throw new InvalidOperationException(
                $"Cannot reapply corporate overlay to previously published version '{target.Version}' in immutable feed '{feed.Slug}'.");
        }

        var overlay = CorporateOverlayEngine.ParseJson(package.CorporateOverlayJson)
                      ?? throw new InvalidOperationException(
                          $"Package '{package.PackageIdentifier}' has no corporate overlay configured.");

        var currentManifest = JsonSerializer.Deserialize<ManifestVersion>(
                                  target.ManifestJson, WinGetJsonSerializer.Options)
                              ?? throw new InvalidOperationException(
                                  $"Stored manifest for '{package.PackageIdentifier}@{target.Version}' could not be parsed.");

        var (applied, survivingIndices) = CorporateOverlayEngine.ApplyWithIndices(currentManifest, overlay);
        var sourceInstallers = currentManifest.Installers ?? [];
        var patchedInstallers = applied.Manifest.Installers ?? [];

        var (removedInstallers, survivingPairs) = MatchInstallers(
            sourceInstallers, patchedInstallers, survivingIndices, target.Installers.ToList());

        var removedBlobHashes = removedInstallers
            .Select(e => e.BlobSha256)
            .Where(sha => !string.IsNullOrWhiteSpace(sha))
            .Select(sha => sha!)
            .ToList();

        foreach (var removed in removedInstallers)
            db.Installers.Remove(removed);

        foreach (var (entity, patched) in survivingPairs)
        {
            entity.Scope = patched.Scope;
            entity.Switches = patched.InstallerSwitches is null
                ? null
                : new InstallerSwitchesRecord
                {
                    Silent = patched.InstallerSwitches.Silent,
                    SilentWithProgress = patched.InstallerSwitches.SilentWithProgress,
                    Interactive = patched.InstallerSwitches.Interactive,
                    InstallLocation = patched.InstallerSwitches.InstallLocation,
                    Log = patched.InstallerSwitches.Log,
                    Upgrade = patched.InstallerSwitches.Upgrade,
                    Custom = patched.InstallerSwitches.Custom,
                    Repair = patched.InstallerSwitches.Repair,
                };
            entity.ExpectedReturnCodes = patched.ExpectedReturnCodes is { Count: > 0 }
                ? patched.ExpectedReturnCodes.Select(e => new InstallerExpectedReturnCodeRecord
                {
                    InstallerReturnCode = e.InstallerReturnCode,
                    ReturnResponse = e.ReturnResponse,
                    ReturnResponseUrl = e.ReturnResponseUrl,
                }).ToList()
                : null;
        }

        var canonicalInstallers = patchedInstallers.ToList();
        var (tags, monikers, commands) = PackagePublishService.ExtractSearchMetadata(
            applied.Manifest, applied.Manifest.DefaultLocale, canonicalInstallers);
        var survivingEntities = survivingPairs.Select(p => p.Entity).ToList();

        target.Channel = applied.Manifest.Channel?.Trim();
        target.ManifestJson = WinGetJsonSerializer.Serialize(applied.Manifest);
        target.Tags = tags;
        target.Monikers = monikers;
        target.Commands = commands;
        target.SearchText = PackagePublishService.BuildSearchText(
            package.PackageIdentifier, applied.Manifest, tags, monikers, commands, survivingEntities);
        package.UpdatedAt = timeProvider.GetUtcNow();

        await db.SaveChangesAsync(cancellationToken);

        if (removedBlobHashes.Count > 0)
            await blobRegistry.DecrementRefCountsAsync(removedBlobHashes, cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(feed.Slug), cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.Package(feed.Slug, package.PackageIdentifier), cancellationToken);

        var detail = (await queryService.GetVersionDetailAsync(
            feed.Id, package.PackageIdentifier, target.Version, includeUnpublished: true, cancellationToken))!;
        return (detail, applied.RemovedInstallerCount, applied.AppliedRules);
    }

    internal static (List<Installer> Removed, List<(Installer Entity, InstallerManifest Patched)> Surviving)
        MatchInstallers(
            IReadOnlyList<InstallerManifest> sourceInstallers,
            IReadOnlyList<InstallerManifest> patchedInstallers,
            List<int> survivingIndices,
            List<Installer> dbInstallers)
    {
        var removed = new List<Installer>();
        var surviving = new List<(Installer Entity, InstallerManifest Patched)>();

        // Index by InstallerIdentifier when unique; otherwise fall back to positional matching via survivingIndices.
        var dbById = new Dictionary<string, Installer>(StringComparer.OrdinalIgnoreCase);
        var idsUnique = dbInstallers.All(e => !string.IsNullOrWhiteSpace(e.InstallerIdentifier)) &&
                        dbInstallers.All(e => dbById.TryAdd(e.InstallerIdentifier!, e));

        var sourceIdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceIdsUniqueAndMatched =
            sourceInstallers.Count == dbInstallers.Count &&
            sourceInstallers.All(s =>
                !string.IsNullOrWhiteSpace(s.InstallerIdentifier) &&
                sourceIdSet.Add(s.InstallerIdentifier) &&
                dbById.ContainsKey(s.InstallerIdentifier));

        if (idsUnique && sourceIdsUniqueAndMatched)
        {
            var survivingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var patched in patchedInstallers)
            {
                if (!string.IsNullOrWhiteSpace(patched.InstallerIdentifier) &&
                    dbById.TryGetValue(patched.InstallerIdentifier, out var entity))
                {
                    survivingSet.Add(patched.InstallerIdentifier);
                    surviving.Add((entity, patched));
                }
            }

            foreach (var entity in dbInstallers.Where(e => !survivingSet.Contains(e.InstallerIdentifier!)))
                removed.Add(entity);

            return (removed, surviving);
        }

        var orderedDb = dbInstallers.OrderBy(e => e.Id).ToList();
        if (orderedDb.Count != sourceInstallers.Count ||
            !Enumerable.Range(0, orderedDb.Count).All(i =>
                string.Equals(orderedDb[i].InstallerSha256, sourceInstallers[i].InstallerSha256,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(orderedDb[i].Architecture, sourceInstallers[i].Architecture,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(orderedDb[i].InstallerType, sourceInstallers[i].InstallerType,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    NullIfWhiteSpace(orderedDb[i].InstallerLocale),
                    NullIfWhiteSpace(sourceInstallers[i].InstallerLocale),
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    NullIfWhiteSpace(orderedDb[i].Scope),
                    NullIfWhiteSpace(sourceInstallers[i].Scope),
                    StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "Cannot safely reapply overlay because installer identities are missing or ambiguous.");
        }

        var survivingIndexSet = survivingIndices.ToHashSet();
        var patchedCursor = 0;

        for (var i = 0; i < orderedDb.Count; i++)
        {
            if (survivingIndexSet.Contains(i) && patchedCursor < patchedInstallers.Count)
            {
                surviving.Add((orderedDb[i], patchedInstallers[patchedCursor]));
                patchedCursor++;
            }
            else
            {
                removed.Add(orderedDb[i]);
            }
        }

        return (removed, surviving);
    }

    private static void EnsureNotVirtual(Feed feed)
    {
        if (feed.FeedType == FeedType.Virtual)
        {
            throw new InvalidOperationException(
                "Corporate overlays are not supported on Virtual feeds. Configure overlays on member Hosted or Mirror feeds instead.");
        }
    }

    private async Task<Package> RequirePackageAsync(
        Feed feed,
        string packageIdentifier,
        bool track,
        CancellationToken cancellationToken)
    {
        var query = track ? db.Packages : db.Packages.AsNoTracking();
        return await query.FirstOrDefaultAsync(
                   p => p.FeedId == feed.Id && p.PackageIdentifier == packageIdentifier.Trim(),
                   cancellationToken)
               ?? throw new KeyNotFoundException(
                   $"Package '{packageIdentifier}' was not found in feed '{feed.Slug}'.");
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<PackageVersion> ResolveTargetVersionAsync(
        Package package,
        string? version,
        bool includeUnpublished,
        CancellationToken cancellationToken)
    {
        var query = db.PackageVersions
            .AsNoTracking()
            .Where(v => v.PackageId == package.Id);

        if (!includeUnpublished)
            query = query.Where(v => v.Status == PackageVersionStatus.Published);

        if (!string.IsNullOrWhiteSpace(version))
        {
            var trimmedVersion = version.Trim();
            var candidates = await query
                .Select(v => new { v.Id, v.Version })
                .ToListAsync(cancellationToken);
            var matched = candidates.FirstOrDefault(
                              v => string.Equals(v.Version, trimmedVersion, StringComparison.OrdinalIgnoreCase))
                          ?? throw new KeyNotFoundException(
                              $"Package version '{package.PackageIdentifier}@{version}' was not found.");

            return await query.FirstOrDefaultAsync(v => v.Id == matched.Id, cancellationToken)
                   ?? throw new KeyNotFoundException(
                       $"Package version '{package.PackageIdentifier}@{version}' was not found.");
        }

        return await query
                   .OrderByDescending(v => v.PublishedAt ?? v.CreatedAt)
                   .FirstOrDefaultAsync(cancellationToken)
               ?? throw new KeyNotFoundException(
                   $"Package '{package.PackageIdentifier}' has no accessible versions to preview.");
    }

    private static CorporateOverlayDto ToDto(Feed feed, Package package) =>
        new(
            package.Id,
            feed.Slug,
            package.PackageIdentifier,
            CorporateOverlayEngine.ParseJson(package.CorporateOverlayJson),
            package.UpdatedAt);
}
