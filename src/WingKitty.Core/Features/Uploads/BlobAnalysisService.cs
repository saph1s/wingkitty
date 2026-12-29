using System.Text;
using Microsoft.EntityFrameworkCore;
using WingKitty.Analyzers;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Storage;

namespace WingKitty.Core.Features.Uploads;

public sealed record BlobAnalysisResponse(
    string Sha256,
    string OriginalFileName,
    long SizeBytes,
    string DetectedInstallerType,
    string? DetectedArchitecture,
    string? ProductName,
    string? Publisher,
    string? ProductVersion,
    string? ProductCode,
    string? UpgradeCode,
    string? PackageFamilyName,
    string? NestedInstallerType,
    IReadOnlyList<string>? NestedRelativePaths,
    string? SignatureSha256,
    string? SuggestedSilentSwitch,
    string? SuggestedPackageIdentifier,
    string? IconBlobSha256,
    InstallerAuthenticodeRecord? Authenticode,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> LintHints);

public sealed class BlobAnalysisService(
    AppDbContext db,
    IBlobStore blobStore,
    BlobRegistryService blobRegistry,
    BinaryAnalyzerRegistry analyzerRegistry)
{
    public async Task<BlobAnalysisResponse> AnalyzeBlobAsync(
        string sha256,
        bool persistIconBlob = false,
        Guid? requiredFeedId = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = BlobStorageKey.NormalizeSha256(sha256);
        if (requiredFeedId.HasValue &&
            !await blobRegistry.IsBlobAssociatedWithFeedAsync(requiredFeedId.Value, normalized, cancellationToken))
        {
            throw new KeyNotFoundException($"Blob '{normalized}' was not found in the specified feed.");
        }

        var blob = await db.Blobs
                       .AsNoTracking()
                       .FirstOrDefaultAsync(b => b.Sha256 == normalized, cancellationToken)
                   ?? throw new KeyNotFoundException($"Blob '{normalized}' was not found.");

        var localPath = blobStore.TryGetLocalFilePath(blob.StorageKey);
        string? tempFile = null;

        try
        {
            var inspectionPath = localPath;
            if (inspectionPath is null || !File.Exists(inspectionPath))
            {
                var ext = Path.GetExtension(blob.OriginalFileName);
                tempFile = Path.Combine(Path.GetTempPath(), $"wk-analyze-{Guid.NewGuid():N}{ext}");
                await using var source = await blobStore.OpenReadAsync(blob.StorageKey, cancellationToken)
                                         ?? throw new KeyNotFoundException(
                                             $"Stored object for blob '{normalized}' was not found.");
                await using var target = new FileStream(
                    tempFile,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    81_920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await source.CopyToAsync(target, 81_920, cancellationToken);
                inspectionPath = tempFile;
            }

            return await AnalyzeLocalFileAsync(
                inspectionPath,
                blob.Sha256,
                blob.OriginalFileName,
                blob.SizeBytes,
                persistIconBlob,
                requiredFeedId,
                cancellationToken);
        }
        finally
        {
            if (tempFile is not null)
            {
                try
                {
                    if (File.Exists(tempFile))
                        File.Delete(tempFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort temp cleanup
                }
            }
        }
    }

    public async Task<BlobAnalysisResponse> AnalyzeLocalFileAsync(
        string localFilePath,
        string sha256,
        string originalFileName,
        long sizeBytes,
        bool persistIconBlob = false,
        Guid? associateIconWithFeedId = null,
        CancellationToken cancellationToken = default)
    {
        var raw = await analyzerRegistry.AnalyzeAsync(localFilePath, originalFileName, cancellationToken);
        if (raw is null)
        {
            return new BlobAnalysisResponse(
                sha256,
                originalFileName,
                sizeBytes,
                InferTypeFromExtension(originalFileName),
                null,
                Path.GetFileNameWithoutExtension(originalFileName),
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                ["unsupported_binary_format"],
                []);
        }

        string? iconBlobSha = null;
        if (persistIconBlob && raw.ExtractedIconPng is { Length: > 0 })
        {
            iconBlobSha = await StoreIconBlobAsync(
                raw.ExtractedIconPng, originalFileName, associateIconWithFeedId, cancellationToken);
        }

        var authRecord = ToAuthenticodeRecord(raw.Authenticode);
        var warnings = raw.Warnings?.ToArray() ?? [];
        var lintHints = BuildLintHints(raw, authRecord);
        var suggestedId = BuildSuggestedPackageIdentifier(raw.Publisher, raw.ProductName, originalFileName);

        return new BlobAnalysisResponse(
            sha256,
            originalFileName,
            sizeBytes,
            raw.DetectedInstallerType,
            raw.DetectedArchitecture,
            raw.ProductName,
            raw.Publisher,
            raw.ProductVersion,
            raw.ProductCode,
            raw.UpgradeCode,
            raw.PackageFamilyName,
            raw.NestedInstallerType,
            raw.NestedRelativePaths,
            raw.SignatureSha256,
            raw.SuggestedSilentSwitch,
            suggestedId,
            iconBlobSha,
            authRecord,
            warnings,
            lintHints);
    }

    public static InstallerAuthenticodeRecord? ToAuthenticodeRecord(AuthenticodeSignatureInfo? info) =>
        info is null
            ? null
            : new InstallerAuthenticodeRecord
            {
                IsSigned = info.IsSigned,
                IsCryptographicallyValid = info.IsCryptographicallyValid,
                Subject = info.Subject,
                Issuer = info.Issuer,
                Thumbprint = info.Thumbprint,
                SignatureAlgorithmOid = info.SignatureAlgorithmOid,
                DigestAlgorithm = info.DigestAlgorithm,
                IsPostQuantum = info.IsPostQuantum,
                NotBefore = info.NotBefore,
                NotAfter = info.NotAfter,
                IsChainTrusted = info.IsChainTrusted,
                HasCodeSigningEku = info.HasCodeSigningEku,
            };

    private async Task<string> StoreIconBlobAsync(
        byte[] iconPng,
        string originalFileName,
        Guid? associateWithFeedId,
        CancellationToken cancellationToken)
    {
        var iconName = $"{Path.GetFileNameWithoutExtension(originalFileName)}-icon.png";
        await using var ms = new MemoryStream(iconPng, writable: false);
        var stored = await blobStore.PutAsync(ms, iconName, "image/png", cancellationToken);
        var registered = await blobRegistry.RegisterOrDeduplicateAsync(
            stored, iconName, "image/png", incrementRefCount: false, cancellationToken);

        if (associateWithFeedId.HasValue)
        {
            await blobRegistry.AssociateWithFeedAsync(associateWithFeedId.Value, registered.Blob.Sha256,
                cancellationToken);
        }

        return registered.Blob.Sha256;
    }

    private static string[] BuildLintHints(BinaryAnalysisResult raw, InstallerAuthenticodeRecord? auth)
    {
        var hints = new List<string>();
        var type = raw.DetectedInstallerType;

        if (auth is { IsSigned: false })
            hints.Add("hint_unsigned_installer");
        else if (auth is { IsSigned: true, IsCryptographicallyValid: false })
            hints.Add("hint_invalid_authenticode");

        if (string.Equals(type, "msi", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(raw.ProductCode))
                hints.Add("hint_missing_product_code");

            hints.Add("hint_consider_3010_return_code");
        }
        else if (string.Equals(type, "exe", StringComparison.OrdinalIgnoreCase) &&
                 string.IsNullOrWhiteSpace(raw.SuggestedSilentSwitch))
        {
            hints.Add("hint_specify_silent_switch");
            hints.Add("hint_add_arp_entries");
        }

        if (string.Equals(type, "zip", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(raw.NestedInstallerType))
        {
            hints.Add("hint_specify_nested_installer");
        }

        return hints.ToArray();
    }

    internal static string? BuildSuggestedPackageIdentifier(
        string? publisher,
        string? productName,
        string originalFileName)
    {
        var pubSeg = SanitizeIdentifierSegment(publisher);
        var nameSeg = SanitizeIdentifierSegment(productName ?? Path.GetFileNameWithoutExtension(originalFileName));

        if (string.IsNullOrEmpty(nameSeg))
            return null;

        return string.IsNullOrEmpty(pubSeg)
            ? $"Corp.{nameSeg}"
            : $"{pubSeg}.{nameSeg}";
    }

    private static string SanitizeIdentifierSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        var capitalizeNext = true;
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(capitalizeNext ? char.ToUpperInvariant(ch) : ch);
                capitalizeNext = false;
                if (sb.Length >= 32)
                    break;
            }
            else
            {
                capitalizeNext = true;
            }
        }

        return sb.ToString();
    }

    private static string InferTypeFromExtension(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".msi" => "msi",
            ".msix" or ".msixbundle" => "msix",
            ".appx" or ".appxbundle" => "appx",
            ".zip" => "zip",
            ".ttf" or ".otf" => "font",
            _ => "exe",
        };
}
