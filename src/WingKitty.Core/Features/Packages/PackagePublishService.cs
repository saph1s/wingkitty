using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Overlays;
using WingKitty.Core.Features.Uploads;
using WingKitty.Core.Storage;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Versioning;
using WingKitty.Protocol.Yaml;

namespace WingKitty.Core.Features.Packages;

public sealed class PackagePublishService(
    AppDbContext db,
    PackageQueryService queryService,
    BlobRegistryService blobRegistry,
    BlobAnalysisService blobAnalysisService,
    HybridCache cache,
    TimeProvider timeProvider)
{
    public Task<PackageVersionDetailDto> PublishFromCommandAsync(
        Feed feed,
        PublishPackageVersionCommand command,
        Guid? actorUserId,
        bool canPublishDirectly,
        CancellationToken cancellationToken = default) =>
        PublishFromCommandAsync(feed, command, actorUserId, canPublishDirectly, null, cancellationToken);

    public async Task<PackageVersionDetailDto> PublishFromCommandAsync(
        Feed feed,
        PublishPackageVersionCommand command,
        Guid? actorUserId,
        bool canPublishDirectly,
        IReadOnlyDictionary<string, BlobAnalysisResponse>? precomputedAnalyses,
        CancellationToken cancellationToken = default)
    {
        if (command.Installers.Count == 0)
            throw new ArgumentException("At least one installer is required.");

        var locale = string.IsNullOrWhiteSpace(command.PackageLocale) ? "en-US" : command.PackageLocale.Trim();
        var defaultLocale = new DefaultLocaleManifest
        {
            PackageLocale = locale,
            Publisher = command.Publisher.Trim(),
            PackageName = command.PackageName.Trim(),
            License = command.License.Trim(),
            ShortDescription = command.ShortDescription.Trim(),
            Description = command.Description?.Trim(),
            Moniker = command.Moniker?.Trim(),
            PackageUrl = command.PackageUrl?.Trim(),
            PublisherUrl = command.PublisherUrl?.Trim(),
            LicenseUrl = command.LicenseUrl?.Trim(),
            ReleaseNotes = command.ReleaseNotes?.Trim(),
            Tags = command.Tags is { Count: > 0 }
                ? command.Tags
                    .Select(t => t.Trim())
                    .Where(t => !string.IsNullOrEmpty(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : null,
        };

        var (manifestInstallers, blobBindings) = BuildManifestInstallers(command.Installers);

        var parsed = new ParsedWinGetManifest(
            command.PackageIdentifier.Trim(),
            new ManifestVersion
            {
                PackageVersion = command.PackageVersion.Trim(),
                Channel = command.Channel?.Trim(),
                DefaultLocale = defaultLocale,
                Installers = manifestInstallers,
            });

        return await SaveManifestVersionAsync(
            feed,
            parsed,
            blobBindings,
            new PublishActorContext(actorUserId, command.PublishImmediately, canPublishDirectly, precomputedAnalyses),
            cancellationToken);
    }

    public async Task<PackageVersionDetailDto> ImportYamlAsync(
        Feed feed,
        IReadOnlyList<YamlManifestFileInput> yamlFiles,
        IReadOnlyDictionary<int, string>? installerBlobBindings,
        Guid? actorUserId,
        bool publishImmediately,
        bool canPublishDirectly,
        CancellationToken cancellationToken = default)
    {
        var parsed = WinGetYamlManifestParser.Parse(yamlFiles);
        return await ImportParsedManifestAsync(
            feed,
            parsed,
            installerBlobBindings,
            actorUserId,
            publishImmediately,
            canPublishDirectly,
            cancellationToken);
    }

    public Task<PackageVersionDetailDto> ImportParsedManifestAsync(
        Feed feed,
        ParsedWinGetManifest parsed,
        IReadOnlyDictionary<int, string>? installerBlobBindings,
        Guid? actorUserId,
        bool publishImmediately,
        bool canPublishDirectly,
        CancellationToken cancellationToken = default) =>
        ImportParsedManifestAsync(
            feed, parsed, installerBlobBindings, actorUserId, publishImmediately, canPublishDirectly,
            upstreamKind: null, upstreamRef: null, cancellationToken);

    public async Task<PackageVersionDetailDto> ImportParsedManifestAsync(
        Feed feed,
        ParsedWinGetManifest parsed,
        IReadOnlyDictionary<int, string>? installerBlobBindings,
        Guid? actorUserId,
        bool publishImmediately,
        bool canPublishDirectly,
        UpstreamKind? upstreamKind,
        string? upstreamRef,
        CancellationToken cancellationToken = default)
    {
        var normalizedBindings = installerBlobBindings is null
            ? new Dictionary<int, string>()
            : installerBlobBindings
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
                .ToDictionary(kv => kv.Key, kv => BlobStorageKey.NormalizeSha256(kv.Value));

        return await SaveManifestVersionAsync(
            feed,
            parsed,
            normalizedBindings,
            new PublishActorContext(
                actorUserId, publishImmediately, canPublishDirectly, null, upstreamKind, upstreamRef),
            cancellationToken);
    }

    private async Task<PackageVersionDetailDto> SaveManifestVersionAsync(
        Feed feed,
        ParsedWinGetManifest parsed,
        Dictionary<int, string> blobBindings,
        PublishActorContext actor,
        CancellationToken cancellationToken)
    {
        if (feed.FeedType == FeedType.Virtual)
        {
            throw new InvalidOperationException(
                "Cannot publish packages directly into a Virtual feed. Publish to one of its target feeds instead.");
        }

        var sourceInstallers = parsed.Version.Installers ?? [];
        if (sourceInstallers.Count == 0)
            throw new ArgumentException("Manifest must include at least one installer.");

        foreach (var key in blobBindings.Keys)
        {
            if (key < 0 || key >= sourceInstallers.Count)
                throw new ArgumentException($"Installer blob binding index {key} is out of range.");
        }

        var now = timeProvider.GetUtcNow();
        var packageId = parsed.PackageIdentifier.Trim();
        var versionStr = parsed.Version.PackageVersion.Trim();
        var defaultLocale = parsed.Version.DefaultLocale;
        var status = ResolveInitialStatus(feed, actor.PublishImmediately, actor.CanPublishDirectly);

        var (package, isNewPackage) = await ResolveOrCreatePackageAsync(
            feed, packageId, versionStr, defaultLocale, status, now, cancellationToken);

        if (actor.UpstreamKind.HasValue && (isNewPackage || status == PackageVersionStatus.Published))
        {
            package.UpstreamKind = actor.UpstreamKind.Value;
            if (!string.IsNullOrWhiteSpace(actor.UpstreamRef))
                package.UpstreamRef = actor.UpstreamRef.Trim();
        }

        var (effectiveManifest, effectiveInstallers, effectiveBlobBindings) =
            ApplyStoredOverlay(package, parsed.Version, sourceInstallers, blobBindings);
        defaultLocale = effectiveManifest.DefaultLocale;

        var prepared = await PrepareInstallersAsync(
            feed, effectiveInstallers, effectiveBlobBindings, actor.PrecomputedAnalyses, now, cancellationToken);

        if (prepared.ExtractedIconSha is not null &&
            string.IsNullOrWhiteSpace(package.IconBlobSha256) &&
            (isNewPackage || status == PackageVersionStatus.Published))
        {
            package.IconBlobSha256 = prepared.ExtractedIconSha;
            prepared.ReferencedBlobs.Add(prepared.ExtractedIconSha);
        }

        var canonicalVersion = effectiveManifest with { Installers = prepared.CanonicalInstallers };
        var manifestJson = WinGetJsonSerializer.Serialize(canonicalVersion);
        var (tags, monikers, commands) =
            ExtractSearchMetadata(effectiveManifest, defaultLocale, prepared.CanonicalInstallers);

        var packageVersion = new PackageVersion
        {
            Package = package,
            Version = versionStr,
            NormalizedVersion = WinGetVersionComparer.Normalize(versionStr),
            Channel = effectiveManifest.Channel?.Trim(),
            Status = status,
            DefaultLocale = defaultLocale.PackageLocale,
            ManifestJson = manifestJson,
            SearchText = BuildSearchText(packageId, canonicalVersion, tags, monikers, commands, prepared.Entities),
            Tags = tags,
            Monikers = monikers,
            Commands = commands,
            CreatedByUserId = actor.ActorUserId,
            CreatedAt = now,
            PublishedAt = status == PackageVersionStatus.Published ? now : null,
            Installers = prepared.Entities,
        };

        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        db.PackageVersions.Add(packageVersion);
        await db.SaveChangesAsync(cancellationToken);

        await blobRegistry.IncrementRefCountsAsync(prepared.ReferencedBlobs, cancellationToken);
        await blobRegistry.AssociateWithFeedAsync(feed.Id, prepared.ReferencedBlobs, cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        await cache.RemoveByTagAsync(WingKittyCacheTags.Feed(feed.Slug), cancellationToken);
        await cache.RemoveByTagAsync(WingKittyCacheTags.Package(feed.Slug, packageId), cancellationToken);

        return (await queryService.GetVersionDetailAsync(feed.Id, packageId, versionStr, includeUnpublished: true,
            cancellationToken))!;
    }

    private async Task<(Package Package, bool IsNew)> ResolveOrCreatePackageAsync(
        Feed feed,
        string packageId,
        string versionStr,
        DefaultLocaleManifest defaultLocale,
        PackageVersionStatus status,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var package = await db.Packages.FirstOrDefaultAsync(
            p => p.FeedId == feed.Id && p.PackageIdentifier == packageId,
            cancellationToken);

        if (package is null)
        {
            package = new Package
            {
                FeedId = feed.Id,
                PackageIdentifier = packageId,
                DefaultName = defaultLocale.PackageName ?? packageId,
                DefaultPublisher = defaultLocale.Publisher ?? "Unknown",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Packages.Add(package);
            return (package, true);
        }

        var dup = await db.PackageVersions.AnyAsync(
            v => v.PackageId == package.Id && v.Version == versionStr,
            cancellationToken);
        if (dup)
        {
            throw new InvalidOperationException(
                $"Version '{versionStr}' of '{packageId}' already exists in feed '{feed.Slug}'.");
        }

        // Only overwrite live catalog display metadata when publishing a version >= the highest Published version.
        if (status == PackageVersionStatus.Published)
        {
            var publishedVersions = await db.PackageVersions
                .AsNoTracking()
                .Where(v => v.PackageId == package.Id && v.Status == PackageVersionStatus.Published)
                .Select(v => v.Version)
                .ToListAsync(cancellationToken);

            var highest = publishedVersions.Count > 0
                ? publishedVersions.Max(WinGetVersionComparer.Instance)
                : null;
            if (highest is null || WinGetVersionComparer.Instance.Compare(versionStr, highest) >= 0)
            {
                package.DefaultName = defaultLocale.PackageName ?? package.DefaultName;
                package.DefaultPublisher = defaultLocale.Publisher ?? package.DefaultPublisher;
            }

            package.UpdatedAt = now;
        }

        return (package, false);
    }

    private async Task<PreparedInstallersResult> PrepareInstallersAsync(
        Feed feed,
        IReadOnlyList<InstallerManifest> sourceInstallers,
        Dictionary<int, string> blobBindings,
        IReadOnlyDictionary<string, BlobAnalysisResponse>? precomputedAnalyses,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var requiredBlobs = blobBindings.Values.Distinct(StringComparer.Ordinal).ToArray();
        var feedAssociatedBlobs = requiredBlobs.Length > 0
            ? await blobRegistry.GetFeedAssociatedBlobsAsync(feed.Id, requiredBlobs, cancellationToken)
            : new HashSet<string>(StringComparer.Ordinal);
        var existingBlobs = requiredBlobs.Length > 0
            ? await db.Blobs
                .AsNoTracking()
                .Where(b => requiredBlobs.Contains(b.Sha256))
                .Select(b => b.Sha256)
                .ToHashSetAsync(StringComparer.Ordinal, cancellationToken)
            : new HashSet<string>(StringComparer.Ordinal);

        var referencedBlobs = new List<string>();
        var canonicalInstallers = new List<InstallerManifest>(sourceInstallers.Count);
        var installerEntities = new List<Installer>(sourceInstallers.Count);
        var seenInstallerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var analysisCache = new Dictionary<string, BlobAnalysisResponse>(StringComparer.Ordinal);
        string? extractedIconSha = null;

        for (var i = 0; i < sourceInstallers.Count; i++)
        {
            var inst = sourceInstallers[i];
            string? boundBlobSha = null;
            if (blobBindings.TryGetValue(i, out var bound))
            {
                if (!existingBlobs.Contains(bound) || !feedAssociatedBlobs.Contains(bound))
                    throw new KeyNotFoundException($"Uploaded blob '{bound}' was not found in feed '{feed.Slug}'.");

                boundBlobSha = bound;
                referencedBlobs.Add(bound);
            }

            var effectiveSha256 = ValidateInstallerSource(inst, boundBlobSha, i);
            var installerIdentifier = string.IsNullOrWhiteSpace(inst.InstallerIdentifier)
                ? $"{inst.Architecture}-{inst.InstallerType}-{i + 1}".ToLowerInvariant()
                : inst.InstallerIdentifier.Trim();

            if (!seenInstallerIds.Add(installerIdentifier))
                throw new ArgumentException($"Duplicate InstallerIdentifier '{installerIdentifier}' in manifest.");

            var (authenticode, analyzedSigSha, iconSha) = await AnalyzeBoundBlobAsync(
                feed.Id, boundBlobSha, i, precomputedAnalyses, analysisCache, cancellationToken);

            if (extractedIconSha is null && !string.IsNullOrWhiteSpace(iconSha))
                extractedIconSha = iconSha;

            AuthenticodePolicyValidator.ValidateForFeed(feed, boundBlobSha, authenticode, installerIdentifier, now);

            var resolvedSigSha = inst.SignatureSha256?.Trim().ToLowerInvariant() ?? analyzedSigSha;
            canonicalInstallers.Add(inst with
            {
                InstallerIdentifier = installerIdentifier,
                InstallerUrl = boundBlobSha is not null ? null : inst.InstallerUrl?.Trim(),
                InstallerSha256 = effectiveSha256,
                SignatureSha256 = resolvedSigSha,
            });

            installerEntities.Add(MapInstallerEntity(
                inst, installerIdentifier, boundBlobSha, effectiveSha256, resolvedSigSha, authenticode));
        }

        return new PreparedInstallersResult(canonicalInstallers, installerEntities, referencedBlobs, extractedIconSha);
    }

    private async Task<(InstallerAuthenticodeRecord? Authenticode, string? SignatureSha256, string? IconSha)>
        AnalyzeBoundBlobAsync(
            Guid feedId,
            string? boundBlobSha,
            int index,
            IReadOnlyDictionary<string, BlobAnalysisResponse>? precomputedAnalyses,
            Dictionary<string, BlobAnalysisResponse> analysisCache,
            CancellationToken cancellationToken)
    {
        if (boundBlobSha is null)
            return (null, null, null);

        if (precomputedAnalyses is not null && precomputedAnalyses.TryGetValue(boundBlobSha, out var precomputed))
            return (precomputed.Authenticode, precomputed.SignatureSha256, precomputed.IconBlobSha256);

        if (!analysisCache.TryGetValue(boundBlobSha, out var analysis))
        {
            try
            {
                analysis = await blobAnalysisService.AnalyzeBlobAsync(
                    boundBlobSha, persistIconBlob: true, requiredFeedId: feedId, cancellationToken: cancellationToken);
                analysisCache[boundBlobSha] = analysis;
            }
            catch (InvalidOperationException ex)
            {
                throw new ArgumentException($"Installer #{index + 1} failed binary safety analysis: {ex.Message}", ex);
            }
        }

        return (analysis.Authenticode, analysis.SignatureSha256, analysis.IconBlobSha256);
    }

    private static string ValidateInstallerSource(InstallerManifest inst, string? boundBlobSha, int index)
    {
        var effectiveSha256 = boundBlobSha ?? inst.InstallerSha256?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(effectiveSha256) || !BlobStorageKey.IsValidSha256(effectiveSha256))
        {
            throw new ArgumentException(
                $"Installer #{index + 1} requires either a valid uploaded BlobSha256 or a 64-char InstallerSha256.");
        }

        if (boundBlobSha is null)
        {
            if (string.IsNullOrWhiteSpace(inst.InstallerUrl))
            {
                throw new ArgumentException(
                    $"Installer #{index + 1} requires either an uploaded BlobSha256 or an ExternalUrl.");
            }

            if (!Uri.TryCreate(inst.InstallerUrl.Trim(), UriKind.Absolute, out var externalUri) ||
                (externalUri.Scheme != Uri.UriSchemeHttp && externalUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException(
                    $"Installer #{index + 1} ExternalUrl must be an absolute HTTP or HTTPS URL.");
            }
        }

        return effectiveSha256;
    }

    private static (List<InstallerManifest> Installers, Dictionary<int, string> BlobBindings) BuildManifestInstallers(
        IReadOnlyList<PublishInstallerInput> inputs)
    {
        var manifestInstallers = new List<InstallerManifest>(inputs.Count);
        var blobBindings = new Dictionary<int, string>();

        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            if (!string.IsNullOrWhiteSpace(input.BlobSha256))
                blobBindings[i] = BlobStorageKey.NormalizeSha256(input.BlobSha256);

            IReadOnlyList<AppsAndFeaturesEntry>? arpEntries = null;
            if (input.ArpEntries is { Count: > 0 })
            {
                arpEntries = input.ArpEntries;
            }
            else if (!string.IsNullOrWhiteSpace(input.UpgradeCode))
            {
                arpEntries =
                [
                    new AppsAndFeaturesEntry
                    {
                        UpgradeCode = input.UpgradeCode.Trim(),
                        ProductCode = input.ProductCode?.Trim(),
                    }
                ];
            }

            manifestInstallers.Add(new InstallerManifest
            {
                Architecture = input.Architecture.Trim(),
                InstallerType = input.InstallerType.Trim(),
                NestedInstallerType = input.NestedInstallerType?.Trim(),
                NestedInstallerFiles = input.NestedInstallerFiles is { Count: > 0 } ? input.NestedInstallerFiles : null,
                Scope = input.Scope?.Trim(),
                InstallerLocale = input.InstallerLocale?.Trim(),
                InstallerUrl = input.ExternalUrl?.Trim(),
                InstallerSha256 = input.InstallerSha256?.Trim().ToLowerInvariant(),
                ProductCode = input.ProductCode?.Trim(),
                PackageFamilyName = input.PackageFamilyName?.Trim(),
                InstallerSwitches = input.Switches,
                AppsAndFeaturesEntries = arpEntries,
                ExpectedReturnCodes = input.ExpectedReturnCodes is { Count: > 0 } ? input.ExpectedReturnCodes : null,
                Dependencies = input.Dependencies,
                Commands = input.Commands is { Count: > 0 } ? input.Commands : null,
                UpgradeBehavior = input.UpgradeBehavior?.Trim(),
                ElevationRequirement = input.ElevationRequirement?.Trim(),
            });
        }

        return (manifestInstallers, blobBindings);
    }

    internal static (string[] Tags, string[] Monikers, string[] Commands) ExtractSearchMetadata(
        ManifestVersion version,
        DefaultLocaleManifest defaultLocale,
        List<InstallerManifest> canonicalInstallers)
    {
        var tags = (defaultLocale.Tags ?? [])
            .Concat((version.Locales ?? []).SelectMany(l => l.Tags ?? []))
            .Select(t => t.Trim().ToLowerInvariant())
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var monikers = string.IsNullOrWhiteSpace(defaultLocale.Moniker)
            ? Array.Empty<string>()
            : [defaultLocale.Moniker.Trim().ToLowerInvariant()];

        var commands = canonicalInstallers
            .SelectMany(i => i.Commands ?? [])
            .Select(c => c.Trim().ToLowerInvariant())
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return (tags, monikers, commands);
    }

    private static Installer MapInstallerEntity(
        InstallerManifest inst,
        string installerIdentifier,
        string? boundBlobSha,
        string effectiveSha256,
        string? signatureSha256,
        InstallerAuthenticodeRecord? authenticode) =>
        new()
        {
            InstallerIdentifier = installerIdentifier,
            Architecture = inst.Architecture.Trim(),
            InstallerType = inst.InstallerType.Trim(),
            NestedInstallerType = inst.NestedInstallerType?.Trim(),
            Scope = inst.Scope?.Trim(),
            InstallerLocale = inst.InstallerLocale?.Trim(),
            ExternalUrl = boundBlobSha is null ? inst.InstallerUrl?.Trim() : null,
            BlobSha256 = boundBlobSha,
            InstallerSha256 = effectiveSha256,
            SignatureSha256 = signatureSha256,
            ProductCode = inst.ProductCode?.Trim()
                          ?? inst.AppsAndFeaturesEntries?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.ProductCode))
                              ?.ProductCode,
            UpgradeCode = inst.AppsAndFeaturesEntries?.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.UpgradeCode))
                ?.UpgradeCode,
            PackageFamilyName = inst.PackageFamilyName?.Trim(),
            Switches = inst.InstallerSwitches is null
                ? null
                : new InstallerSwitchesRecord
                {
                    Silent = inst.InstallerSwitches.Silent,
                    SilentWithProgress = inst.InstallerSwitches.SilentWithProgress,
                    Interactive = inst.InstallerSwitches.Interactive,
                    InstallLocation = inst.InstallerSwitches.InstallLocation,
                    Log = inst.InstallerSwitches.Log,
                    Upgrade = inst.InstallerSwitches.Upgrade,
                    Custom = inst.InstallerSwitches.Custom,
                    Repair = inst.InstallerSwitches.Repair,
                },
            ArpEntries = inst.AppsAndFeaturesEntries is { Count: > 0 }
                ? inst.AppsAndFeaturesEntries.Select(a => new InstallerArpEntryRecord
                {
                    DisplayName = a.DisplayName,
                    Publisher = a.Publisher,
                    DisplayVersion = a.DisplayVersion,
                    ProductCode = a.ProductCode,
                    UpgradeCode = a.UpgradeCode,
                    InstallerType = a.InstallerType,
                }).ToList()
                : null,
            ExpectedReturnCodes = inst.ExpectedReturnCodes is { Count: > 0 }
                ? inst.ExpectedReturnCodes.Select(e => new InstallerExpectedReturnCodeRecord
                {
                    InstallerReturnCode = e.InstallerReturnCode,
                    ReturnResponse = e.ReturnResponse,
                    ReturnResponseUrl = e.ReturnResponseUrl,
                }).ToList()
                : null,
            DependenciesJson = inst.Dependencies is not null
                ? JsonSerializer.Serialize(inst.Dependencies, WinGetJsonSerializer.Options)
                : null,
            Authenticode = authenticode,
            ScanStatus = ScanStatus.Skipped,
        };

    private static PackageVersionStatus ResolveInitialStatus(Feed feed, bool publishImmediately,
        bool canPublishDirectly)
    {
        if (!publishImmediately)
            return PackageVersionStatus.Draft;

        if (feed.RequireFourEyesApproval || !canPublishDirectly)
            return PackageVersionStatus.PendingApproval;

        return PackageVersionStatus.Published;
    }

    internal static string BuildSearchText(
        string packageId,
        ManifestVersion version,
        string[] tags,
        string[] monikers,
        string[] commands,
        List<Installer> installers)
    {
        var sb = new StringBuilder(512);
        AppendToken(sb, packageId);
        AppendToken(sb, version.DefaultLocale.PackageName);
        AppendToken(sb, version.DefaultLocale.Publisher);
        AppendToken(sb, version.DefaultLocale.ShortDescription);
        AppendToken(sb, version.DefaultLocale.Description);

        foreach (var t in tags)
            AppendToken(sb, t);

        foreach (var m in monikers)
            AppendToken(sb, m);

        foreach (var c in commands)
            AppendToken(sb, c);

        foreach (var inst in installers)
        {
            AppendToken(sb, inst.ProductCode);
            AppendToken(sb, inst.UpgradeCode);
            AppendToken(sb, inst.PackageFamilyName);
            if (inst.ArpEntries is not null)
            {
                foreach (var arp in inst.ArpEntries)
                {
                    AppendToken(sb, arp.DisplayName);
                    AppendToken(sb, arp.Publisher);
                    AppendToken(sb, arp.ProductCode);
                    AppendToken(sb, arp.UpgradeCode);
                }
            }
        }

        return sb.ToString().Trim().ToLowerInvariant();
    }

    private static void AppendToken(StringBuilder sb, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        if (sb.Length > 0)
            sb.Append(' ');

        sb.Append(value.Trim());
    }

    private static (ManifestVersion Manifest, IReadOnlyList<InstallerManifest> Installers, Dictionary<int, string>
        BlobBindings) ApplyStoredOverlay(
            Package package,
            ManifestVersion manifest,
            IReadOnlyList<InstallerManifest> sourceInstallers,
            Dictionary<int, string> blobBindings)
    {
        var overlay = CorporateOverlayEngine.ParseJson(package.CorporateOverlayJson);
        if (overlay is null)
            return (manifest, sourceInstallers, blobBindings);

        var (applied, survivingIndices) = CorporateOverlayEngine.ApplyWithIndices(manifest, overlay);

        var remappedBindings = new Dictionary<int, string>();
        for (var newIndex = 0; newIndex < survivingIndices.Count; newIndex++)
        {
            var oldIndex = survivingIndices[newIndex];
            if (blobBindings.TryGetValue(oldIndex, out var blobSha))
                remappedBindings[newIndex] = blobSha;
        }

        return (applied.Manifest, applied.Manifest.Installers ?? [], remappedBindings);
    }

    private sealed record PublishActorContext(
        Guid? ActorUserId,
        bool PublishImmediately,
        bool CanPublishDirectly,
        IReadOnlyDictionary<string, BlobAnalysisResponse>? PrecomputedAnalyses,
        UpstreamKind? UpstreamKind = null,
        string? UpstreamRef = null);

    private sealed record PreparedInstallersResult(
        List<InstallerManifest> CanonicalInstallers,
        List<Installer> Entities,
        List<string> ReferencedBlobs,
        string? ExtractedIconSha);
}
