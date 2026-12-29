using System.Buffers;
using System.Formats.Asn1;
using System.Security.Cryptography;
using PeNet;
using PeNet.FileParser;
using PeNet.Header.Pe;
using PeNet.Header.Resource;

namespace WingKitty.Analyzers;

/// <summary>
/// Analyzes Windows PE (<c>.exe</c>) installers using <see cref="PeNet"/>:
/// detects architecture, version resources, installer framework (Inno Setup, NSIS, WiX Burn, Squirrel),
/// embedded PNG icons, and Linux-native Authenticode signature verification.
/// </summary>
public sealed class PeBinaryAnalyzer(AuthenticodeTrustOptions? trustOptions = null) : IBinaryAnalyzer
{
    private const int MaxIconBytes = 256 * 1024;
    private const int SignatureScanBytes = 2 * 1024 * 1024;
    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public bool CanAnalyze(string fileName) =>
        fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    public async Task<BinaryAnalysisResult> AnalyzeAsync(
        string filePath,
        string originalFileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        using var mmf = TryOpenMemoryMapped(filePath);
        if (mmf is null || !PeFile.TryParse(mmf, out var peFile) || peFile is null)
        {
            return new BinaryAnalysisResult(
                DetectedInstallerType: "exe",
                DetectedArchitecture: null,
                ProductName: null,
                Publisher: null,
                ProductVersion: null,
                ProductCode: null,
                UpgradeCode: null,
                PackageFamilyName: null,
                NestedInstallerType: null,
                NestedRelativePaths: null,
                Authenticode: AuthenticodeVerifier.NotSigned,
                ExtractedIconPng: null,
                Warnings: ["invalid_pe_header"]);
        }

        var warnings = new List<string>();
        var architecture = MapArchitecture(peFile.ImageNtHeaders?.FileHeader.Machine);
        var stringTable = TryReadVersionStringTable(peFile, warnings);

        var productName = CleanValue(stringTable?.ProductName)
                          ?? CleanValue(stringTable?.FileDescription);
        var publisher = CleanValue(stringTable?.CompanyName);
        var productVersion = NormalizeVersion(CleanValue(stringTable?.ProductVersion)
                                              ?? CleanValue(stringTable?.FileVersion));

        var (installerType, silentSwitch) = await DetectInstallerFrameworkAsync(
            filePath, peFile, stringTable, cancellationToken);
        var authenticode = TryVerifyPeAuthenticode(peFile, trustOptions, warnings);
        var iconPng = ExtractLargestPngIcon(peFile);

        if (!authenticode.IsSigned)
            warnings.Add("unsigned_binary");
        else if (!authenticode.IsCryptographicallyValid)
            warnings.Add("invalid_authenticode_signature");

        return new BinaryAnalysisResult(
            DetectedInstallerType: installerType,
            DetectedArchitecture: architecture,
            ProductName: productName,
            Publisher: publisher,
            ProductVersion: productVersion,
            ProductCode: null,
            UpgradeCode: null,
            PackageFamilyName: null,
            NestedInstallerType: null,
            NestedRelativePaths: null,
            Authenticode: authenticode,
            ExtractedIconPng: iconPng,
            SuggestedSilentSwitch: silentSwitch,
            Warnings: warnings.Count > 0 ? warnings : null);
    }

    internal static string? MapArchitecture(MachineType? machine) =>
        machine switch
        {
            MachineType.Amd64 => "x64",
            MachineType.I386 => "x86",
            MachineType.Arm64 => "arm64",
            MachineType.Arm or MachineType.ArmNt => "arm",
            _ => null,
        };

    private static StringTable? TryReadVersionStringTable(PeFile peFile, List<string> warnings)
    {
        try
        {
            return SelectStringTable(peFile.Resources?.VsVersionInfo?.StringFileInfo?.StringTable);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException
                                       or OverflowException or IOException or FormatException)
        {
            warnings.Add("corrupt_pe_resources");
            return null;
        }
    }

    private static AuthenticodeSignatureInfo TryVerifyPeAuthenticode(
        PeFile peFile,
        AuthenticodeTrustOptions? trustOptions,
        List<string> warnings)
    {
        try
        {
            return AuthenticodeVerifier.VerifyPeFile(peFile, trustOptions);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException
                                       or OverflowException or IOException or FormatException or CryptographicException
                                       or AsnContentException)
        {
            warnings.Add("corrupt_pe_authenticode");
            return new AuthenticodeSignatureInfo(
                IsSigned: true,
                IsCryptographicallyValid: false,
                Subject: null,
                Issuer: null,
                Thumbprint: null,
                SignatureAlgorithmOid: null,
                DigestAlgorithm: null,
                IsPostQuantum: false,
                NotBefore: null,
                NotAfter: null);
        }
    }

    private static StringTable? SelectStringTable(StringTable[]? tables)
    {
        if (tables is null || tables.Length == 0)
            return null;

        // Prefer English (0409*) table when multiple languages exist.
        return tables.FirstOrDefault(t => t?.SzKey?.StartsWith("0409", StringComparison.OrdinalIgnoreCase) == true)
               ?? tables.FirstOrDefault(t => t is not null);
    }

    private static async Task<(string InstallerType, string? SilentSwitch)> DetectInstallerFrameworkAsync(
        string filePath,
        PeFile peFile,
        StringTable? stringTable,
        CancellationToken cancellationToken)
    {
        var sectionNames = (peFile.ImageSectionHeaders ?? [])
            .Select(s => s?.Name)
            .Where(name => !string.IsNullOrEmpty(name))
            .ToArray();

        if (sectionNames.Any(s => string.Equals(s, ".wixburn", StringComparison.OrdinalIgnoreCase)))
            return ("burn", "/quiet /norestart");

        if (sectionNames.Any(s => string.Equals(s, ".ndata", StringComparison.OrdinalIgnoreCase)))
            return ("nullsoft", "/S");

        var combinedMeta = string.Join(
            ' ',
            stringTable?.FileDescription,
            stringTable?.ProductName,
            stringTable?.InternalName,
            stringTable?.Comments,
            stringTable?.OriginalFilename);

        if (combinedMeta.Contains("Inno Setup", StringComparison.OrdinalIgnoreCase))
            return ("inno", "/VERYSILENT /NORESTART");

        if (combinedMeta.Contains("Nullsoft", StringComparison.OrdinalIgnoreCase) ||
            combinedMeta.Contains("NSIS", StringComparison.OrdinalIgnoreCase))
        {
            return ("nullsoft", "/S");
        }

        if (combinedMeta.Contains("WiX Burn", StringComparison.OrdinalIgnoreCase))
            return ("burn", "/quiet /norestart");

        if (combinedMeta.Contains("Squirrel", StringComparison.OrdinalIgnoreCase))
            return ("exe", "--silent");

        // Bounded scan of first 2 MiB (and tail 512 KiB) for well-known bootstrapper markers.
        var marker = await ScanBootstrapperMarkersAsync(filePath, cancellationToken);
        return marker switch
        {
            "inno" => ("inno", "/VERYSILENT /NORESTART"),
            "nullsoft" => ("nullsoft", "/S"),
            "burn" => ("burn", "/quiet /norestart"),
            _ => ("exe", null),
        };
    }

    private static async Task<string?> ScanBootstrapperMarkersAsync(string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81_920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var headLen = (int)Math.Min(fs.Length, SignatureScanBytes);
            var headBuf = ArrayPool<byte>.Shared.Rent(headLen);
            try
            {
                var totalRead = await ReadUpToAsync(fs, headBuf, headLen, cancellationToken);
                var detected = MatchMarkers(headBuf.AsSpan(0, totalRead));
                if (detected is not null || fs.Length <= SignatureScanBytes)
                    return detected;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(headBuf);
            }

            // Also inspect the last 512 KiB where Burn / Inno trailers may sit.
            var tailLen = (int)Math.Min(fs.Length - SignatureScanBytes, 512 * 1024);
            fs.Seek(-tailLen, SeekOrigin.End);
            var tailBuf = ArrayPool<byte>.Shared.Rent(tailLen);
            try
            {
                var tailRead = await ReadUpToAsync(fs, tailBuf, tailLen, cancellationToken);
                return MatchMarkers(tailBuf.AsSpan(0, tailRead));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tailBuf);
            }
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<int> ReadUpToAsync(
        FileStream fs,
        byte[] buffer,
        int length,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < length)
        {
            var read = await fs.ReadAsync(buffer.AsMemory(total, length - total), cancellationToken);
            if (read <= 0)
                break;

            total += read;
        }

        return total;
    }

    private static MMFile? TryOpenMemoryMapped(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < 64)
                return null;

            return new MMFile(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? MatchMarkers(ReadOnlySpan<byte> data)
    {
        if (ContainsAscii(data, "Inno Setup Setup Data"u8) ||
            ContainsAscii(data, "Inno Setup Messages"u8))
        {
            return "inno";
        }

        if (ContainsAscii(data, "NullsoftInst"u8) ||
            ContainsAscii(data, "Nullsoft.NSIS.exehead"u8))
        {
            return "nullsoft";
        }

        if (ContainsAscii(data, ".wixburn"u8) ||
            ContainsAscii(data, "WixBundleManifest"u8))
        {
            return "burn";
        }

        return null;
    }

    private static bool ContainsAscii(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
        haystack.IndexOf(needle) >= 0;

    private static byte[]? ExtractLargestPngIcon(PeFile peFile)
    {
        try
        {
            return peFile.Icons()
                .Where(icon => icon is { Length: >= 8 and <= MaxIconBytes } &&
                               icon.AsSpan(0, 8).SequenceEqual(PngMagic))
                .OrderByDescending(icon => icon.Length)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException
                                       or OverflowException)
        {
            return null;
        }
    }

    private static string? CleanValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var cleaned = value.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        return cleaned.Length > 0 ? cleaned : null;
    }

    private static string? NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        // Replace Windows comma-separated FileVersion ("1, 2, 3, 0") with dot notation.
        var normalized = raw.Replace(", ", ".", StringComparison.Ordinal)
            .Replace(",", ".", StringComparison.Ordinal)
            .Trim();
        return normalized.Length > 0 ? normalized : null;
    }
}
