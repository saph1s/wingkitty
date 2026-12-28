using System.IO.Compression;
using System.Security.Cryptography;

namespace WingKitty.Analyzers;

/// <summary>
/// Server-side repackager that combines an <c>.msi</c> installer with one or more <c>.mst</c>
/// transform files and optional companion files (<c>.cab</c>, <c>config.xml</c>, licenses) into a
/// WinGet-compatible <c>.zip</c> archive (<c>NestedInstallerType: msi</c>) with safe
/// <c>TRANSFORMS="..."</c> silent switches and strict path traversal protection.
/// </summary>
public static class MsiTransformRepackager
{
    public const long DefaultMaxTotalPayloadBytes = 4L * 1024 * 1024 * 1024;
    private const int MaxBundleFileCount = 128;

    public static async Task<MsiRepackageResult> RepackageAsync(
        MsiRepackageRequest request,
        string outputZipPath,
        long maxTotalBytes = DefaultMaxTotalPayloadBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputZipPath);

        var primaryPath = ZipSafetyGuard.ValidateAndNormalizeEntryPath(request.PrimaryMsi.RelativePath);
        if (!primaryPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Primary installer must be a .msi file.", nameof(request));

        var transforms = request.Transforms;
        var companions = request.CompanionFiles ?? [];
        if (transforms.Count == 0 && companions.Count == 0)
        {
            throw new ArgumentException(
                "At least one .mst transform or companion file is required to repackage an MSI bundle.");
        }

        if (1 + transforms.Count + companions.Count > MaxBundleFileCount)
            throw new ArgumentException($"MSI bundle cannot contain more than {MaxBundleFileCount} files.");

        var (entries, normalizedTransforms) = CollectAndValidateEntries(
            request.PrimaryMsi.FilePath, primaryPath, transforms, companions, maxTotalBytes);

        var parentDir = Path.GetDirectoryName(outputZipPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        try
        {
            await WriteZipArchiveAsync(outputZipPath, entries, cancellationToken);
            var (sha256, sha512, sizeBytes) = await ComputeHashesAsync(outputZipPath, cancellationToken);

            var zipFileName = SanitizeOutputZipFileName(request.OutputFileName, primaryPath);
            var transformsArg = normalizedTransforms.Count > 0
                ? $" TRANSFORMS=\"{string.Join(';', normalizedTransforms.Select(t => t.Replace('/', '\\')))}\""
                : string.Empty;

            return new MsiRepackageResult(
                ZipFilePath: outputZipPath,
                ZipFileName: zipFileName,
                Sha256: sha256,
                Sha512: sha512,
                SizeBytes: sizeBytes,
                NestedInstallerType: "msi",
                PrimaryMsiRelativePath: primaryPath,
                TransformRelativePaths: normalizedTransforms,
                IncludedRelativePaths: entries.Select(e => e.EntryName).ToArray(),
                RecommendedSilentSwitch: $"/qn /norestart{transformsArg}",
                RecommendedSilentWithProgressSwitch: $"/qb /norestart{transformsArg}");
        }
        catch
        {
            TryDeletePartialFile(outputZipPath);
            throw;
        }
    }

    private static (List<(string SourcePath, string EntryName)> Entries, List<string> NormalizedTransforms)
        CollectAndValidateEntries(
            string primarySourcePath,
            string primaryPath,
            IReadOnlyList<RepackageFileEntry> transforms,
            IReadOnlyList<RepackageFileEntry> companions,
            long maxTotalBytes)
    {
        var entries = new List<(string SourcePath, string EntryName)>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RegisterEntry(string sourcePath, string rawRelativePath, bool isTransform)
        {
            var normalized = ZipSafetyGuard.ValidateAndNormalizeEntryPath(rawRelativePath);
            if (isTransform)
            {
                if (!normalized.EndsWith(".mst", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Transform file '{normalized}' must have a .mst extension.");

                if (!ZipSafetyGuard.IsSafeMstTransformPath(normalized))
                    throw new ArgumentException($"Transform filename '{normalized}' contains disallowed characters.");
            }

            if (!File.Exists(sourcePath))
                throw new FileNotFoundException($"Bundle source file '{normalized}' was not found.", sourcePath);

            if (!seenNames.Add(normalized))
                throw new ArgumentException($"Duplicate file path '{normalized}' in MSI bundle.");

            entries.Add((sourcePath, normalized));
        }

        RegisterEntry(primarySourcePath, primaryPath, isTransform: false);

        var normalizedTransforms = new List<string>(transforms.Count);
        foreach (var mst in transforms)
        {
            var norm = ZipSafetyGuard.ValidateAndNormalizeEntryPath(mst.RelativePath);
            RegisterEntry(mst.FilePath, norm, isTransform: true);
            normalizedTransforms.Add(norm);
        }

        foreach (var companion in companions)
            RegisterEntry(companion.FilePath, companion.RelativePath, isTransform: false);

        long totalSourceBytes = 0;
        foreach (var (sourcePath, _) in entries)
        {
            var len = new FileInfo(sourcePath).Length;
            if (len > maxTotalBytes - totalSourceBytes)
            {
                throw new InvalidOperationException(
                    $"Combined MSI bundle payload exceeds maximum limit of {maxTotalBytes} bytes.");
            }

            totalSourceBytes += len;
        }

        return (entries, normalizedTransforms);
    }

    private static async Task WriteZipArchiveAsync(
        string outputZipPath,
        List<(string SourcePath, string EntryName)> entries,
        CancellationToken cancellationToken)
    {
        await using var outStream = new FileStream(
            outputZipPath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.None,
            81_920,
            FileOptions.Asynchronous);
        await using var archive = new ZipArchive(outStream, ZipArchiveMode.Create, leaveOpen: true);

        foreach (var (sourcePath, entryName) in entries)
        {
            // .msi and .cab files are already cabinet-compressed; Fastest avoids CPU waste on multi-GB installers.
            var ext = Path.GetExtension(entryName);
            var level = ext.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".cab", StringComparison.OrdinalIgnoreCase)
                ? CompressionLevel.Fastest
                : CompressionLevel.Optimal;

            var entry = archive.CreateEntry(entryName, level);
            await using var entryStream = await entry.OpenAsync(cancellationToken);
            await using var src = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81_920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await src.CopyToAsync(entryStream, 81_920, cancellationToken);
        }
    }

    private static string SanitizeOutputZipFileName(string? requested, string primaryPath)
    {
        var fallback = $"{Path.GetFileNameWithoutExtension(primaryPath)}-bundle.zip";
        if (string.IsNullOrWhiteSpace(requested))
            return fallback;

        var leaf = requested.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()
            ?.Trim();
        if (string.IsNullOrWhiteSpace(leaf) || leaf is "." or "..")
            return fallback;

        var cleaned = new string(leaf.Where(c => !char.IsControl(c) && c != ':').ToArray()).Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
            return fallback;

        return cleaned.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? cleaned : $"{cleaned}.zip";
    }

    private static void TryDeletePartialFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup
        }
    }

    private static async Task<(string Sha256, string Sha512, long SizeBytes)> ComputeHashesAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        long total = 0;

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[81_920];
        while (true)
        {
            var read = await fs.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
                break;

            sha256.AppendData(buffer, 0, read);
            sha512.AppendData(buffer, 0, read);
            total += read;
        }

        return (
            Convert.ToHexStringLower(sha256.GetHashAndReset()),
            Convert.ToHexStringLower(sha512.GetHashAndReset()),
            total);
    }
}
