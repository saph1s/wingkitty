using System.Collections.Frozen;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace WingKitty.Analyzers;

public sealed record ZipInspectionSummary(
    int EntryCount,
    long TotalUncompressedBytes,
    IReadOnlyList<string> NormalizedEntryPaths);

/// <summary>
/// Guards untrusted ZIP, MSIX, and repackaged archives against Zip Bombs, path traversal,
/// Windows ADS/reserved device names, duplicate entry shadowing, and unsafe transform paths.
/// </summary>
public static partial class ZipSafetyGuard
{
    public const int DefaultMaxEntries = 2_000;
    public const long DefaultMaxSingleEntryBytes = 4L * 1024 * 1024 * 1024;
    public const long DefaultMaxTotalUncompressedBytes = 8L * 1024 * 1024 * 1024;
    public const double DefaultMaxCompressionRatio = 100.0;
    private const long RatioCheckThresholdBytes = 1024L * 1024L;

    private static readonly FrozenSet<string> WindowsReservedNames = new[]
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9._/\- ]+\.mst$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SafeTransformPathRegex();

    public static bool IsSafeMstTransformPath(string normalizedPath) =>
        !string.IsNullOrWhiteSpace(normalizedPath) &&
        !normalizedPath.StartsWith(' ') &&
        !normalizedPath.EndsWith(' ') &&
        SafeTransformPathRegex().IsMatch(normalizedPath);

    public static string ValidateAndNormalizeEntryPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new InvalidOperationException("Archive entry path cannot be empty.");

        if (rawPath.Contains('\0', StringComparison.Ordinal))
            throw new InvalidOperationException("Archive entry path contains a null character.");

        var normalized = rawPath.Replace('\\', '/').Trim();
        if (normalized.StartsWith('/') || normalized.EndsWith('/'))
            throw new InvalidOperationException($"Archive entry path '{rawPath}' must be a relative file path.");

        if (normalized.Contains(':', StringComparison.Ordinal))
            throw new InvalidOperationException($"Archive entry path '{rawPath}' cannot contain drive or ADS colons.");

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            throw new InvalidOperationException($"Archive entry path '{rawPath}' is invalid.");

        var invalidSegment = segments.FirstOrDefault(IsForbiddenSegment);
        if (invalidSegment is not null)
        {
            throw new InvalidOperationException(
                $"Archive entry path '{rawPath}' contains forbidden traversal, reserved, or control segment '{invalidSegment}'.");
        }

        return string.Join('/', segments);
    }

    public static ZipInspectionSummary InspectArchive(
        ZipArchive archive,
        int maxEntries = DefaultMaxEntries,
        long maxSingleEntryBytes = DefaultMaxSingleEntryBytes,
        long maxTotalUncompressedBytes = DefaultMaxTotalUncompressedBytes,
        double maxCompressionRatio = DefaultMaxCompressionRatio)
    {
        ArgumentNullException.ThrowIfNull(archive);

        if (archive.Entries.Count > maxEntries)
        {
            throw new InvalidOperationException(
                $"Archive contains {archive.Entries.Count} entries, exceeding the maximum allowed limit of {maxEntries}.");
        }

        long totalUncompressed = 0;
        var paths = new List<string>(archive.Entries.Count);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            var safePath = ValidateArchiveEntry(
                entry, seenPaths, totalUncompressed, maxSingleEntryBytes, maxTotalUncompressedBytes,
                maxCompressionRatio);
            if (safePath is null)
                continue;

            totalUncompressed += entry.Length;
            paths.Add(safePath);
        }

        return new ZipInspectionSummary(paths.Count, totalUncompressed, paths);
    }

    private static string? ValidateArchiveEntry(
        ZipArchiveEntry entry,
        HashSet<string> seenPaths,
        long totalUncompressed,
        long maxSingleEntryBytes,
        long maxTotalUncompressedBytes,
        double maxCompressionRatio)
    {
        // Skip pure directory markers after checking traversal segments (reject bare root "/" markers).
        if (IsDirectoryMarker(entry))
        {
            var trimmedDir = entry.FullName.TrimEnd('/', '\\');
            if (string.IsNullOrEmpty(trimmedDir))
            {
                throw new InvalidOperationException(
                    $"Archive contains invalid root directory entry '{entry.FullName}'.");
            }

            ValidateAndNormalizeEntryPath(trimmedDir);
            return null;
        }

        var safePath = ValidateAndNormalizeEntryPath(entry.FullName);
        if (!seenPaths.Add(safePath))
        {
            throw new InvalidOperationException(
                $"Archive contains duplicate entry path '{safePath}' (case-insensitive collision).");
        }

        ValidateEntrySizeAndRatio(
            entry, safePath, totalUncompressed, maxSingleEntryBytes, maxTotalUncompressedBytes, maxCompressionRatio);
        return safePath;
    }

    private static bool IsDirectoryMarker(ZipArchiveEntry entry) =>
        string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'));

    private static void ValidateEntrySizeAndRatio(
        ZipArchiveEntry entry,
        string safePath,
        long totalUncompressed,
        long maxSingleEntryBytes,
        long maxTotalUncompressedBytes,
        double maxCompressionRatio)
    {
        if (entry.Length < 0 || entry.Length > maxSingleEntryBytes)
        {
            throw new InvalidOperationException(
                $"Archive entry '{safePath}' uncompressed size ({entry.Length} bytes) exceeds limit of {maxSingleEntryBytes} bytes.");
        }

        if (entry.Length >= RatioCheckThresholdBytes)
        {
            var ratio = (double)entry.Length / Math.Max(1L, entry.CompressedLength);
            if (ratio > maxCompressionRatio)
            {
                throw new InvalidOperationException(
                    $"Archive entry '{safePath}' has suspicious compression ratio ({ratio:F1}x > {maxCompressionRatio:F0}x).");
            }
        }

        if (entry.Length > maxTotalUncompressedBytes - totalUncompressed)
        {
            throw new InvalidOperationException(
                $"Archive total uncompressed size exceeds maximum allowed limit of {maxTotalUncompressedBytes} bytes.");
        }
    }

    public static async Task<byte[]> ReadEntryBytesBoundedAsync(
        ZipArchiveEntry entry,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        if (entry.Length > maxBytes)
        {
            throw new InvalidOperationException(
                $"Archive entry '{entry.FullName}' exceeds bounded read limit of {maxBytes} bytes.");
        }

        await using var source = await entry.OpenAsync(cancellationToken);
        using var ms = new MemoryStream((int)Math.Min(entry.Length > 0 ? entry.Length : 4096, maxBytes));
        var buffer = new byte[16_384];
        long totalRead = 0;

        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
                break;

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Archive entry '{entry.FullName}' expanded beyond {maxBytes} bytes (possible zip bomb).");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    public static async Task ExtractEntryBoundedAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        if (entry.Length > maxBytes)
        {
            throw new InvalidOperationException(
                $"Archive entry '{entry.FullName}' exceeds extraction limit of {maxBytes} bytes.");
        }

        await using var source = await entry.OpenAsync(cancellationToken);
        await using var target = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[81_920];
        long totalWritten = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
                break;

            totalWritten += read;
            if (totalWritten > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Archive entry '{entry.FullName}' expanded beyond {maxBytes} bytes during extraction (possible zip bomb).");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static bool IsForbiddenSegment(string segment)
    {
        var trimmed = segment.TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed is "." or ".." ||
            segment.EndsWith('.') ||
            segment.EndsWith(' ') ||
            segment.Any(char.IsControl))
        {
            return true;
        }

        var stem = trimmed.Split('.', 2)[0];
        return WindowsReservedNames.Contains(stem);
    }
}
