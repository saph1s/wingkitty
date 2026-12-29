using Microsoft.EntityFrameworkCore;
using WingKitty.Analyzers;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Storage;

namespace WingKitty.Core.Features.Uploads;

public sealed record RepackageBlobReference(
    string BlobSha256,
    string? RelativePath = null);

public sealed record MsiRepackageCommand(
    Guid FeedId,
    string PrimaryMsiBlobSha256,
    string? PrimaryMsiFileName,
    IReadOnlyList<RepackageBlobReference> Transforms,
    IReadOnlyList<RepackageBlobReference>? CompanionFiles = null,
    string? OutputFileName = null);

public sealed record MsiRepackageResponse(
    string BlobSha256,
    string Sha512,
    long SizeBytes,
    string ZipFileName,
    string NestedInstallerType,
    string PrimaryMsiRelativePath,
    IReadOnlyList<string> TransformRelativePaths,
    IReadOnlyList<string> IncludedRelativePaths,
    string RecommendedSilentSwitch,
    string RecommendedSilentWithProgressSwitch,
    BlobAnalysisResponse? PrimaryMsiAnalysis);

public sealed class MsiRepackageService(
    AppDbContext db,
    IBlobStore blobStore,
    BlobRegistryService blobRegistry,
    BlobAnalysisService analysisService)
{
    private const int MaxBundleItems = 127;

    public async Task<MsiRepackageResponse> RepackageAsync(
        MsiRepackageCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var companions = command.CompanionFiles ?? [];
        if (command.Transforms.Count + companions.Count > MaxBundleItems)
            throw new ArgumentException($"MSI bundle cannot exceed {MaxBundleItems} transforms and companion files.");

        var allHashes = new HashSet<string>(StringComparer.Ordinal)
        {
            BlobStorageKey.NormalizeSha256(command.PrimaryMsiBlobSha256),
        };
        foreach (var t in command.Transforms)
            allHashes.Add(BlobStorageKey.NormalizeSha256(t.BlobSha256));
        foreach (var c in companions)
            allHashes.Add(BlobStorageKey.NormalizeSha256(c.BlobSha256));

        var feedAuthorizedBlobs = await blobRegistry.GetFeedAssociatedBlobsAsync(
            command.FeedId, allHashes, cancellationToken);
        var unauthorizedHash = allHashes.FirstOrDefault(h => !feedAuthorizedBlobs.Contains(h));
        if (unauthorizedHash is not null)
            throw new KeyNotFoundException($"Uploaded blob '{unauthorizedHash}' was not found in the target feed.");

        var blobsBySha = await db.Blobs
            .AsNoTracking()
            .Where(b => allHashes.Contains(b.Sha256))
            .ToDictionaryAsync(b => b.Sha256, StringComparer.Ordinal, cancellationToken);

        var tempDir = Path.Combine(Path.GetTempPath(), $"wk-repack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var (primaryEntry, primaryBlob) = await MaterializeBlobAsync(
                command.PrimaryMsiBlobSha256,
                command.PrimaryMsiFileName,
                blobsBySha,
                tempDir,
                cancellationToken);

            var transformEntries = new List<RepackageFileEntry>(command.Transforms.Count);
            foreach (var mst in command.Transforms)
            {
                var (entry, _) = await MaterializeBlobAsync(mst.BlobSha256, mst.RelativePath, blobsBySha, tempDir,
                    cancellationToken);
                transformEntries.Add(entry);
            }

            var companionEntries = new List<RepackageFileEntry>(companions.Count);
            foreach (var comp in companions)
            {
                var (entry, _) = await MaterializeBlobAsync(comp.BlobSha256, comp.RelativePath, blobsBySha, tempDir,
                    cancellationToken);
                companionEntries.Add(entry);
            }

            // Analyze the already-materialized local MSI directly (avoids a second S3 download).
            var primaryAnalysis = await analysisService.AnalyzeLocalFileAsync(
                primaryEntry.FilePath,
                primaryBlob.Sha256,
                primaryEntry.RelativePath,
                primaryBlob.SizeBytes,
                persistIconBlob: false,
                cancellationToken: cancellationToken);

            var outputZipPath = Path.Combine(tempDir, "bundle.zip");
            var repackaged = await MsiTransformRepackager.RepackageAsync(
                new MsiRepackageRequest(
                    primaryEntry,
                    transformEntries,
                    companionEntries,
                    command.OutputFileName),
                outputZipPath,
                cancellationToken: cancellationToken);

            await using var zipStream = new FileStream(
                repackaged.ZipFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81_920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var stored =
                await blobStore.PutAsync(zipStream, repackaged.ZipFileName, "application/zip", cancellationToken);
            var registered = await blobRegistry.RegisterOrDeduplicateAsync(
                stored, repackaged.ZipFileName, "application/zip", incrementRefCount: false, cancellationToken);
            var blobEntity = registered.Blob;
            await blobRegistry.AssociateWithFeedAsync(command.FeedId, blobEntity.Sha256, cancellationToken);

            return new MsiRepackageResponse(
                blobEntity.Sha256,
                blobEntity.Sha512,
                blobEntity.SizeBytes,
                repackaged.ZipFileName,
                repackaged.NestedInstallerType,
                repackaged.PrimaryMsiRelativePath,
                repackaged.TransformRelativePaths,
                repackaged.IncludedRelativePaths,
                repackaged.RecommendedSilentSwitch,
                repackaged.RecommendedSilentWithProgressSwitch,
                primaryAnalysis);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort temp cleanup
            }
        }
    }

    private async Task<(RepackageFileEntry Entry, Blob Blob)> MaterializeBlobAsync(
        string rawSha256,
        string? explicitRelativePath,
        Dictionary<string, Blob> blobsBySha,
        string tempDir,
        CancellationToken cancellationToken)
    {
        var normalizedSha = BlobStorageKey.NormalizeSha256(rawSha256);
        if (!blobsBySha.TryGetValue(normalizedSha, out var blob))
            throw new KeyNotFoundException($"Uploaded blob '{normalizedSha}' was not found.");

        var relPath = string.IsNullOrWhiteSpace(explicitRelativePath)
            ? BlobStorageKey.SanitizeFileName(blob.OriginalFileName)
            : explicitRelativePath.Trim();

        var localPath = blobStore.TryGetLocalFilePath(blob.StorageKey);
        if (localPath is not null && File.Exists(localPath))
            return (new RepackageFileEntry(localPath, relPath), blob);

        var tempPath = Path.Combine(tempDir, $"src-{Guid.NewGuid():N}");
        await using var source = await blobStore.OpenReadAsync(blob.StorageKey, cancellationToken)
                                 ?? throw new KeyNotFoundException(
                                     $"Stored object for blob '{normalizedSha}' was not found.");
        await using var target = new FileStream(
            tempPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(target, 81_920, cancellationToken);

        return (new RepackageFileEntry(tempPath, relPath), blob);
    }
}
