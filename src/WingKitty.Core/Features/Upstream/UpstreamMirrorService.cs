using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Overlays;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Options;
using WingKitty.Core.Storage;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Yaml;

namespace WingKitty.Core.Features.Upstream;

public sealed class UpstreamMirrorService(
    AppDbContext db,
    UpstreamSyncService syncService,
    WinGetPkgsManifestFetcher manifestFetcher,
    PackagePublishService publishService,
    IHttpClientFactory httpClientFactory,
    IBlobStore blobStore,
    BlobRegistryService blobRegistry,
    IOptions<WingKittyOptions> optionsAccessor)
{
    private const int MaxRehostInstallersPerVersion = 16;

    public async Task<MirrorImportResultDto> ImportAsync(
        Feed feed,
        MirrorImportCommand command,
        Guid? actorUserId,
        bool canPublishDirectly,
        CancellationToken cancellationToken = default)
    {
        if (feed.FeedType == FeedType.Virtual)
        {
            throw new InvalidOperationException(
                "Cannot import upstream packages directly into a Virtual feed. Select a Hosted or Mirror feed instead.");
        }

        var options = optionsAccessor.Value;
        UpstreamHttpClientFactory.EnsureOutboundAllowed(options);

        var (packageId, targetVersion) = await ResolveTargetVersionAsync(
            command.PackageIdentifier.Trim(), command.Version, cancellationToken);
        var yamlFiles = await manifestFetcher.FetchManifestFilesAsync(packageId, targetVersion, cancellationToken);
        var parsed = WinGetYamlManifestParser.Parse(yamlFiles);

        // Enforce exact match between authorized request identifier/version and parsed upstream YAML.
        if (!string.Equals(parsed.PackageIdentifier, packageId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Upstream manifest PackageIdentifier '{parsed.PackageIdentifier}' does not match requested '{packageId}'.");
        }

        if (!string.Equals(parsed.Version.PackageVersion, targetVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Upstream manifest PackageVersion '{parsed.Version.PackageVersion}' does not match requested '{targetVersion}'.");
        }

        var duplicateExists = await db.PackageVersions
            .AsNoTracking()
            .AnyAsync(
                v => v.Package.FeedId == feed.Id &&
                     v.Package.PackageIdentifier == packageId &&
                     v.Version == parsed.Version.PackageVersion,
                cancellationToken);
        if (duplicateExists)
        {
            throw new InvalidOperationException(
                $"Version '{parsed.Version.PackageVersion}' of '{packageId}' already exists in feed '{feed.Slug}'.");
        }

        var shouldRehost = command.RehostBinaries ?? (feed.FeedType == FeedType.Mirror && feed.MirrorRehostBinaries);
        var sourceInstallers = parsed.Version.Installers ?? [];
        var blobBindings = new Dictionary<int, string>();
        var rehostedCount = 0;

        if (shouldRehost && sourceInstallers.Count > 0)
        {
            var existingPackage = await db.Packages
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    p => p.FeedId == feed.Id && p.PackageIdentifier == parsed.PackageIdentifier,
                    cancellationToken);
            var overlay = CorporateOverlayEngine.ParseJson(existingPackage?.CorporateOverlayJson);
            var indicesToRehost = overlay is not null
                ? CorporateOverlayEngine.FilterInstallerIndices(sourceInstallers, overlay)
                : Enumerable.Range(0, sourceInstallers.Count).ToList();

            var rehostCandidates = indicesToRehost
                .Where(i => !string.IsNullOrWhiteSpace(sourceInstallers[i].InstallerUrl))
                .ToList();
            if (rehostCandidates.Count > MaxRehostInstallersPerVersion)
            {
                throw new InvalidOperationException(
                    $"Upstream version '{packageId}@{targetVersion}' requires re-hosting {rehostCandidates.Count} installers (limit {MaxRehostInstallersPerVersion}).");
            }

            var maxTotalBytes = options.Upstream.MaxRehostFileBytes > long.MaxValue / 2
                ? long.MaxValue
                : options.Upstream.MaxRehostFileBytes * 2;
            long totalRehostedBytes = 0;

            foreach (var index in rehostCandidates)
            {
                var inst = sourceInstallers[index];
                var remainingBytes = maxTotalBytes - totalRehostedBytes;
                if (remainingBytes <= 0)
                {
                    throw new InvalidOperationException(
                        $"Total re-hosted installer size for '{packageId}@{targetVersion}' exceeded the aggregate limit of {maxTotalBytes} bytes.");
                }

                var (blobSha, sizeBytes) = await RehostInstallerWithBudgetAsync(
                    feed.Id, inst, options, remainingBytes, cancellationToken);
                totalRehostedBytes += sizeBytes;
                blobBindings[index] = blobSha;
                rehostedCount++;
            }
        }

        var imported = await publishService.ImportParsedManifestAsync(
            feed,
            parsed,
            blobBindings,
            actorUserId,
            command.PublishImmediately,
            canPublishDirectly,
            upstreamKind: UpstreamKind.WinGetPkgs,
            upstreamRef: parsed.PackageIdentifier,
            cancellationToken);

        var externalCount = imported.Installers.Count(i => i.BlobSha256 is null);
        return new MirrorImportResultDto(
            imported,
            UpstreamKind.WinGetPkgs,
            imported.PackageIdentifier,
            rehostedCount,
            externalCount,
            yamlFiles.Count);
    }

    internal async Task<string> RehostInstallerAsync(
        Guid feedId,
        InstallerManifest installer,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        var (sha256, _) = await RehostInstallerWithBudgetAsync(
            feedId, installer, options, options.Upstream.MaxRehostFileBytes, cancellationToken);
        return sha256;
    }

    private async Task<(string Sha256, long SizeBytes)> RehostInstallerWithBudgetAsync(
        Guid feedId,
        InstallerManifest installer,
        WingKittyOptions options,
        long remainingBytes,
        CancellationToken cancellationToken)
    {
        var safeUrl = UpstreamHttpClientFactory.SanitizeUrlForError(installer.InstallerUrl ?? string.Empty);
        var expectedSha256 = installer.InstallerSha256?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(expectedSha256) || !BlobStorageKey.IsValidSha256(expectedSha256))
        {
            throw new InvalidOperationException(
                $"Cannot re-host installer '{safeUrl}' because the upstream manifest lacks a valid SHA-256 digest.");
        }

        // Validate outbound URL and SSRF rules even before checking CAS cache to prevent existence oracles.
        var uri = await UpstreamHttpClientFactory.ValidateOutboundUriAsync(
            installer.InstallerUrl!, options, cancellationToken);

        // Only reuse CAS blobs already associated with this feed to avoid binding another private feed's blob by hash.
        var existing = await db.FeedBlobs
            .AsNoTracking()
            .Where(fb => fb.FeedId == feedId && fb.BlobSha256 == expectedSha256)
            .Select(fb => fb.Blob)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null && await blobStore.ExistsAsync(existing.StorageKey, cancellationToken))
        {
            if (existing.SizeBytes > remainingBytes)
            {
                throw new InvalidOperationException(
                    $"Total re-hosted installer size for '{safeUrl}' exceeded the aggregate limit.");
            }

            return (existing.Sha256, existing.SizeBytes);
        }

        var effectiveMaxBytes = Math.Min(options.Upstream.MaxRehostFileBytes, remainingBytes);
        var tempDir = UpstreamHttpClientFactory.CreatePrivateTempDirectory("wk-rehost");
        var tempFile = Path.Combine(tempDir, "installer.bin");

        try
        {
            using var client = httpClientFactory.CreateClient(UpstreamHttpClientFactory.HttpClientName);
            using var response = await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
                client, uri, options, configureRequest: null, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Failed to download upstream installer '{safeUrl}' (HTTP {(int)response.StatusCode}).");
            }

            var downloaded = await UpstreamHttpClientFactory.DownloadToFileBoundedAsync(
                response, tempFile, effectiveMaxBytes, cancellationToken);

            if (!string.Equals(downloaded.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"SHA-256 mismatch while re-hosting '{safeUrl}': expected '{expectedSha256}', got '{downloaded.Sha256}'.");
            }

            var fileName = ExtractSafeFileName(uri, installer.InstallerType);
            await using var readStream = new FileStream(
                tempFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81_920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var contentType = downloaded.ContentType ?? "application/octet-stream";
            var stored = await blobStore.PutAsync(readStream, fileName, contentType, cancellationToken);
            await blobRegistry.RegisterOrDeduplicateAsync(
                stored,
                fileName,
                contentType,
                incrementRefCount: false,
                cancellationToken: cancellationToken);
            await blobRegistry.AssociateWithFeedAsync(feedId, stored.Sha256, cancellationToken);

            return (stored.Sha256, downloaded.SizeBytes);
        }
        finally
        {
            UpstreamHttpClientFactory.TryDeleteDirectory(tempDir);
        }
    }

    private async Task<(string PackageIdentifier, string Version)> ResolveTargetVersionAsync(
        string packageIdentifier,
        string? requestedVersion,
        CancellationToken cancellationToken)
    {
        var cached = await syncService.GetPackageAsync(packageIdentifier, cancellationToken);
        var canonicalId = !string.IsNullOrWhiteSpace(cached?.PackageIdentifier)
            ? cached.PackageIdentifier
            : packageIdentifier;

        if (!string.IsNullOrWhiteSpace(requestedVersion))
            return (canonicalId, requestedVersion.Trim());

        if (!string.IsNullOrWhiteSpace(cached?.LatestVersion))
            return (canonicalId, cached.LatestVersion);

        throw new ArgumentException(
            $"Version is required because '{packageIdentifier}' is not yet present in the synced upstream index.");
    }

    private static string ExtractSafeFileName(Uri uri, string installerType)
    {
        var candidate = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(candidate) || candidate is "." or "..")
        {
            var ext = installerType.ToLowerInvariant() switch
            {
                "inno" or "nullsoft" or "wix" or "burn" or "portable" or "exe" => "exe",
                "msix" or "appx" => "msix",
                "zip" => "zip",
                "msi" => "msi",
                _ => "bin",
            };
            candidate = $"installer.{ext}";
        }

        return BlobStorageKey.SanitizeFileName(candidate);
    }
}
