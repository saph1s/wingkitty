using System.Collections.Frozen;
using System.IO.Compression;

namespace WingKitty.Analyzers;

/// <summary>
/// Analyzes <c>.zip</c> installer archives with strict Zip Bomb, duplicate-entry, and path traversal protection,
/// discovering nested <c>.msi</c>, <c>.msix</c>/<c>.appx</c>, or <c>.exe</c> installers and
/// inspecting the primary nested installer for metadata and Authenticode signatures.
/// </summary>
public sealed class ZipBinaryAnalyzer(
    MsiBinaryAnalyzer msiAnalyzer,
    MsixBinaryAnalyzer msixAnalyzer,
    PeBinaryAnalyzer peAnalyzer) : IBinaryAnalyzer
{
    private const long MaxNestedExtractionBytes = 256L * 1024 * 1024;
    private const int MaxReportedNestedPaths = 20;

    // Fail-closed allowlist of strictly inert documentation extensions that cannot alter installer
    // execution, assembly/SxS loading, or external MSI cabinet payloads.
    private static readonly FrozenSet<string> InertCompanionExtensions = new[]
    {
        ".txt", ".md",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public bool CanAnalyze(string fileName) =>
        fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public async Task<BinaryAnalysisResult> AnalyzeAsync(
        string filePath,
        string originalFileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        ZipArchive archive;
        try
        {
            archive = await ZipFile.OpenReadAsync(filePath, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("Uploaded ZIP archive is corrupt or unreadable.", ex);
        }

        await using var _ = archive;
        var inspection = ZipSafetyGuard.InspectArchive(archive);

        var (primaryNestedPath, fallbackNestedType, candidatePaths, mstPaths) =
            SelectNestedTargets(inspection.NormalizedEntryPaths);

        if (primaryNestedPath is null || fallbackNestedType is null)
        {
            return new BinaryAnalysisResult(
                DetectedInstallerType: "zip",
                DetectedArchitecture: null,
                ProductName: null,
                Publisher: null,
                ProductVersion: null,
                ProductCode: null,
                UpgradeCode: null,
                PackageFamilyName: null,
                NestedInstallerType: null,
                NestedRelativePaths: null,
                Authenticode: null,
                ExtractedIconPng: null,
                Warnings: ["no_nested_installer_found"]);
        }

        var warnings = new List<string>();
        BinaryAnalysisResult? nestedResult = null;
        var primaryEntry = FindNormalizedEntry(archive, primaryNestedPath);

        if (primaryEntry is not null)
        {
            if (primaryEntry.Length <= MaxNestedExtractionBytes)
                nestedResult = await AnalyzeNestedEntryAsync(primaryEntry, primaryNestedPath, cancellationToken);
            else
                warnings.Add("nested_installer_exceeds_analysis_limit");
        }

        if (nestedResult?.Warnings is { Count: > 0 })
            warnings.AddRange(nestedResult.Warnings);

        var nestedType = ResolveNestedInstallerType(fallbackNestedType, nestedResult?.DetectedInstallerType);
        var silentSwitch = ResolveSilentSwitch(nestedType, mstPaths, nestedResult?.SuggestedSilentSwitch, warnings);
        var authenticode = ResolveArchiveAuthenticode(
            inspection.NormalizedEntryPaths, primaryNestedPath, nestedResult?.Authenticode, warnings);

        return new BinaryAnalysisResult(
            DetectedInstallerType: "zip",
            DetectedArchitecture: nestedResult?.DetectedArchitecture,
            ProductName: nestedResult?.ProductName,
            Publisher: nestedResult?.Publisher,
            ProductVersion: nestedResult?.ProductVersion,
            ProductCode: nestedResult?.ProductCode,
            UpgradeCode: nestedResult?.UpgradeCode,
            PackageFamilyName: nestedResult?.PackageFamilyName,
            NestedInstallerType: nestedType,
            NestedRelativePaths: candidatePaths,
            Authenticode: authenticode,
            ExtractedIconPng: nestedResult?.ExtractedIconPng,
            SignatureSha256: nestedResult?.SignatureSha256,
            SuggestedSilentSwitch: silentSwitch,
            Warnings: warnings.Count > 0 ? warnings.Distinct(StringComparer.Ordinal).ToArray() : null);
    }

    private static (string? PrimaryPath, string? FallbackType, string[]? Candidates, string[] MstPaths)
        SelectNestedTargets(IReadOnlyList<string> paths)
    {
        var msiPaths = paths
            .Where(p => p.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            .OrderBy(DepthOf)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var msixPaths = paths
            .Where(p => p.EndsWith(".msix", StringComparison.OrdinalIgnoreCase) ||
                        p.EndsWith(".appx", StringComparison.OrdinalIgnoreCase) ||
                        p.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase) ||
                        p.EndsWith(".appxbundle", StringComparison.OrdinalIgnoreCase))
            .OrderBy(DepthOf)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var exePaths = paths
            .Where(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .OrderBy(DepthOf)
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var mstPaths = paths
            .Where(p => p.EndsWith(".mst", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (msiPaths.Length > 0)
            return (msiPaths[0], "msi", msiPaths.Take(MaxReportedNestedPaths).ToArray(), mstPaths);

        if (msixPaths.Length > 0)
        {
            var isAppX = msixPaths[0].EndsWith(".appx", StringComparison.OrdinalIgnoreCase) ||
                         msixPaths[0].EndsWith(".appxbundle", StringComparison.OrdinalIgnoreCase);
            return (msixPaths[0], isAppX ? "appx" : "msix", msixPaths.Take(MaxReportedNestedPaths).ToArray(), mstPaths);
        }

        if (exePaths.Length > 0)
            return (exePaths[0], "portable", exePaths.Take(MaxReportedNestedPaths).ToArray(), mstPaths);

        return (null, null, null, mstPaths);
    }

    private static AuthenticodeSignatureInfo? ResolveArchiveAuthenticode(
        IReadOnlyList<string> allPaths,
        string primaryNestedPath,
        AuthenticodeSignatureInfo? primaryAuth,
        List<string> warnings)
    {
        if (primaryAuth is null)
            return null;

        // Fail closed: do not propagate full archive trust if ANY non-inert companion file
        // (e.g. .cab, .mst, .config, .manifest, .dll, .exe, scripts, extensionless binaries) sits
        // alongside the primary installer, preventing unsigned payload/config/sideload bypasses.
        var hasUnverifiedCompanions = allPaths.Any(path =>
            !string.Equals(path, primaryNestedPath, StringComparison.OrdinalIgnoreCase) &&
            !InertCompanionExtensions.Contains(Path.GetExtension(path)));

        if (!hasUnverifiedCompanions)
            return primaryAuth;

        warnings.Add("archive_contains_unverified_companions");
        return primaryAuth.IsCryptographicallyValid
            ? primaryAuth with { IsCryptographicallyValid = false }
            : primaryAuth;
    }

    private async Task<BinaryAnalysisResult?> AnalyzeNestedEntryAsync(
        ZipArchiveEntry entry,
        string normalizedPath,
        CancellationToken cancellationToken)
    {
        var ext = Path.GetExtension(normalizedPath);
        var tempFile = Path.Combine(Path.GetTempPath(), $"wk-zip-nested-{Guid.NewGuid():N}{ext}");
        try
        {
            await ZipSafetyGuard.ExtractEntryBoundedAsync(entry, tempFile, MaxNestedExtractionBytes, cancellationToken);
            var fileName = Path.GetFileName(normalizedPath);

            if (msiAnalyzer.CanAnalyze(fileName))
                return await msiAnalyzer.AnalyzeAsync(tempFile, fileName, cancellationToken);

            if (msixAnalyzer.CanAnalyze(fileName))
                return await msixAnalyzer.AnalyzeAsync(tempFile, fileName, cancellationToken);

            if (peAnalyzer.CanAnalyze(fileName))
                return await peAnalyzer.AnalyzeAsync(tempFile, fileName, cancellationToken);

            return null;
        }
        finally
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

    private static ZipArchiveEntry? FindNormalizedEntry(ZipArchive archive, string normalizedTarget) =>
        archive.Entries.FirstOrDefault(entry =>
            !IsDirectoryMarker(entry) &&
            string.Equals(
                ZipSafetyGuard.ValidateAndNormalizeEntryPath(entry.FullName),
                normalizedTarget,
                StringComparison.OrdinalIgnoreCase));

    private static bool IsDirectoryMarker(ZipArchiveEntry entry) =>
        string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'));

    private static string ResolveNestedInstallerType(string fallbackType, string? analyzedType)
    {
        if (string.IsNullOrWhiteSpace(analyzedType))
            return fallbackType;

        return string.Equals(analyzedType, "exe", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(fallbackType, "portable", StringComparison.OrdinalIgnoreCase)
            ? "portable"
            : analyzedType;
    }

    private static string? ResolveSilentSwitch(
        string nestedType,
        string[] mstPaths,
        string? analyzedSwitch,
        List<string> warnings)
    {
        if (!string.Equals(nestedType, "msi", StringComparison.OrdinalIgnoreCase) || mstPaths.Length == 0)
            return analyzedSwitch;

        var safePaths = mstPaths.Where(ZipSafetyGuard.IsSafeMstTransformPath).ToArray();
        if (safePaths.Length != mstPaths.Length)
            warnings.Add("unsafe_transform_filename_skipped");

        if (safePaths.Length == 0)
            return analyzedSwitch;

        var transforms = string.Join(';', safePaths.Select(p => p.Replace('/', '\\')));
        return $"/qn /norestart TRANSFORMS=\"{transforms}\"";
    }

    private static int DepthOf(string path) => path.Count(c => c == '/');
}
