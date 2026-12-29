using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace WingKitty.Analyzers;

/// <summary>
/// Analyzes <c>.msix</c>, <c>.appx</c>, <c>.msixbundle</c>, and <c>.appxbundle</c> packages:
/// extracts <c>AppxManifest.xml</c> / <c>AppxBundleManifest.xml</c>, computes Windows
/// <c>PackageFamilyName</c> and <c>SignatureSha256</c>, verifies <c>AppxSignature.p7x</c>
/// Authenticode signature AND all per-entry 64 KiB block hashes declared in <c>AppxBlockMap.xml</c>,
/// and extracts the PNG logo.
/// </summary>
public sealed class MsixBinaryAnalyzer(AuthenticodeTrustOptions? trustOptions = null) : IBinaryAnalyzer
{
    private const int MaxManifestBytes = 2 * 1024 * 1024;
    private const int MaxBlockMapBytes = 16 * 1024 * 1024;
    private const int MaxSignatureBytes = 4 * 1024 * 1024;
    private const int MaxLogoBytes = 256 * 1024;
    private const int AppxBlockSizeBytes = 64 * 1024;
    private const string PublisherIdAlphabet = "0123456789abcdefghjkmnpqrstvwxyz";
    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly FrozenSet<string> BlockMapMetaEntries = new[]
    {
        "AppxSignature.p7x",
        "[Content_Types].xml",
        "AppxBlockMap.xml",
        "AppxMetadata/CodeIntegrity.cat",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public bool CanAnalyze(string fileName) =>
        fileName.EndsWith(".msix", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".appx", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".appxbundle", StringComparison.OrdinalIgnoreCase);

    public async Task<BinaryAnalysisResult> AnalyzeAsync(
        string filePath,
        string originalFileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var isAppX = originalFileName.EndsWith(".appx", StringComparison.OrdinalIgnoreCase) ||
                     originalFileName.EndsWith(".appxbundle", StringComparison.OrdinalIgnoreCase);
        var installerType = isAppX ? "appx" : "msix";

        ZipArchive archive;
        try
        {
            archive = await ZipFile.OpenReadAsync(filePath, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("Uploaded MSIX/APPX package is corrupt or unreadable.", ex);
        }

        await using var _ = archive;
        ZipSafetyGuard.InspectArchive(archive);

        var manifestEntry = FindEntry(archive, "AppxManifest.xml")
                            ?? FindEntry(archive, "AppxMetadata/AppxBundleManifest.xml");

        string? productName = null;
        string? publisherDisplay = null;
        string? productVersion = null;
        string? architecture = null;
        string? packageFamilyName = null;
        string? logoPath = null;
        var warnings = new List<string>();

        if (manifestEntry is not null)
        {
            var manifestBytes = await ZipSafetyGuard.ReadEntryBytesBoundedAsync(
                manifestEntry, MaxManifestBytes, cancellationToken);
            try
            {
                ParseAppxManifest(
                    manifestBytes,
                    out productName,
                    out publisherDisplay,
                    out productVersion,
                    out architecture,
                    out packageFamilyName,
                    out logoPath);
            }
            catch (XmlException)
            {
                warnings.Add("invalid_appx_manifest_xml");
            }
        }
        else
        {
            warnings.Add("missing_appx_manifest");
        }

        var (signatureSha256, authenticode) = await VerifySignatureAsync(archive, cancellationToken);

        if (!authenticode.IsSigned)
            warnings.Add("unsigned_binary");
        else if (!authenticode.IsCryptographicallyValid)
            warnings.Add("invalid_authenticode_signature");

        var iconPng = await TryExtractLogoPngAsync(archive, logoPath, cancellationToken);

        return new BinaryAnalysisResult(
            DetectedInstallerType: installerType,
            DetectedArchitecture: architecture,
            ProductName: productName,
            Publisher: publisherDisplay,
            ProductVersion: productVersion,
            ProductCode: null,
            UpgradeCode: null,
            PackageFamilyName: packageFamilyName,
            NestedInstallerType: null,
            NestedRelativePaths: null,
            Authenticode: authenticode,
            ExtractedIconPng: iconPng,
            SignatureSha256: signatureSha256,
            Warnings: warnings.Count > 0 ? warnings : null);
    }

    /// <summary>
    /// Computes the exact 13-character Windows <c>PublisherId</c> from an AppX publisher DN string
    /// (first 8 bytes of SHA-256 over UTF-16LE bytes, encoded into Crockford-like 5-bit Base32).
    /// </summary>
    public static string ComputePublisherId(string publisher)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publisher);

        var utf16Bytes = Encoding.Unicode.GetBytes(publisher);
        var hash = SHA256.HashData(utf16Bytes);
        Span<byte> padded = stackalloc byte[9];
        hash.AsSpan(0, 8).CopyTo(padded);
        padded[8] = 0;

        Span<char> chars = stackalloc char[13];
        var bitOffset = 0;
        for (var i = 0; i < 13; i++)
        {
            var byteIndex = bitOffset >> 3;
            var shift = bitOffset & 7;
            var combined = (padded[byteIndex] << 8) | padded[byteIndex + 1];
            var symbol = (combined >> (11 - shift)) & 0x1F;
            chars[i] = PublisherIdAlphabet[symbol];
            bitOffset += 5;
        }

        return new string(chars);
    }

    private async Task<(string? SignatureSha256, AuthenticodeSignatureInfo Authenticode)> VerifySignatureAsync(
        ZipArchive archive,
        CancellationToken cancellationToken)
    {
        var sigEntry = FindEntry(archive, "AppxSignature.p7x");
        if (sigEntry is null)
            return (null, AuthenticodeVerifier.NotSigned);

        var sigBytes = await ZipSafetyGuard.ReadEntryBytesBoundedAsync(
            sigEntry, MaxSignatureBytes, cancellationToken);
        var signatureSha256 = Convert.ToHexStringLower(SHA256.HashData(sigBytes));

        var contentTypesEntry = FindEntry(archive, "[Content_Types].xml");
        var blockMapEntry = FindEntry(archive, "AppxBlockMap.xml");
        var codeIntegrityEntry = FindEntry(archive, "AppxMetadata/CodeIntegrity.cat");

        var contentTypesBytes = contentTypesEntry is not null
            ? await ZipSafetyGuard.ReadEntryBytesBoundedAsync(contentTypesEntry, MaxManifestBytes, cancellationToken)
            : [];
        var blockMapBytes = blockMapEntry is not null
            ? await ZipSafetyGuard.ReadEntryBytesBoundedAsync(blockMapEntry, MaxBlockMapBytes, cancellationToken)
            : [];
        var codeIntegrityBytes = codeIntegrityEntry is not null
            ? await ZipSafetyGuard.ReadEntryBytesBoundedAsync(codeIntegrityEntry, MaxSignatureBytes, cancellationToken)
            : [];

        var blockMapContentVerified = blockMapBytes.Length > 0 &&
                                      await VerifyAppxBlockMapContentsAsync(archive, blockMapBytes, cancellationToken);

        var auth = AuthenticodeVerifier.VerifyAppxSignatureP7x(
            sigBytes,
            contentTypesBytes,
            blockMapBytes,
            codeIntegrityBytes,
            blockMapContentVerified,
            trustOptions);
        return (signatureSha256, auth);
    }

    private static async Task<bool> VerifyAppxBlockMapContentsAsync(
        ZipArchive archive,
        byte[] blockMapBytes,
        CancellationToken cancellationToken)
    {
        if (!TryParseAppxBlockMap(blockMapBytes, out var hashAlg, out var expectedFiles))
            return false;

        var entryMap = BuildArchiveEntryMap(archive);
        if (entryMap.Count == 0 || expectedFiles.Count == 0)
            return false;

        var coveredEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalVerifiedBytes = 0;

        foreach (var file in expectedFiles)
        {
            if (!coveredEntries.Add(file.NormalizedPath) ||
                !entryMap.TryGetValue(file.NormalizedPath, out var entry))
            {
                return false;
            }

            var (matched, bytesRead) = await VerifyEntryBlockHashesAsync(
                entry, file.DeclaredSize, hashAlg, file.BlockHashes, totalVerifiedBytes, cancellationToken);
            if (!matched)
                return false;

            totalVerifiedBytes += bytesRead;
        }

        // Every non-packaging-metadata entry in the archive MUST be covered by AppxBlockMap.xml.
        return entryMap.Keys
            .Where(path => !BlockMapMetaEntries.Contains(path))
            .All(coveredEntries.Contains);
    }

    private static bool TryParseAppxBlockMap(
        byte[] blockMapBytes,
        out HashAlgorithmName hashAlgorithm,
        out List<AppxBlockMapFile> files)
    {
        hashAlgorithm = default;
        files = [];

        XDocument doc;
        try
        {
            var settings = CreateHardenedXmlSettings(MaxBlockMapBytes);
            using var ms = new MemoryStream(blockMapBytes);
            using var reader = XmlReader.Create(ms, settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return false;
        }

        var root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "BlockMap", StringComparison.Ordinal))
            return false;

        var mappedAlg = MapBlockMapHashMethod(root.Attribute("HashMethod")?.Value);
        if (mappedAlg is null)
            return false;

        hashAlgorithm = mappedAlg.Value;
        var hashLen = GetHashByteLength(hashAlgorithm);

        foreach (var fileEl in root.Elements().Where(e => e.Name.LocalName == "File"))
        {
            if (!TryParseBlockMapFileElement(fileEl, hashLen, out var parsedFile))
                return false;

            files.Add(parsedFile!);
        }

        return files.Count > 0;
    }

    private static bool TryParseBlockMapFileElement(
        XElement fileEl,
        int expectedHashLen,
        out AppxBlockMapFile? parsed)
    {
        parsed = null;
        var rawName = fileEl.Attribute("Name")?.Value;
        var rawSize = fileEl.Attribute("Size")?.Value;
        if (string.IsNullOrWhiteSpace(rawName) ||
            !long.TryParse(rawSize, NumberStyles.None, CultureInfo.InvariantCulture, out var declaredSize) ||
            declaredSize < 0)
        {
            return false;
        }

        string normalizedPath;
        try
        {
            normalizedPath = ZipSafetyGuard.ValidateAndNormalizeEntryPath(rawName);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        var expectedBlockCount = declaredSize == 0 ? 0L : (declaredSize + AppxBlockSizeBytes - 1) / AppxBlockSizeBytes;
        var blockHashes = new List<byte[]>();

        foreach (var blockEl in fileEl.Elements().Where(e => e.Name.LocalName == "Block"))
        {
            var rawHash = blockEl.Attribute("Hash")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(rawHash))
                return false;

            byte[] hashBytes;
            try
            {
                hashBytes = Convert.FromBase64String(rawHash);
            }
            catch (FormatException)
            {
                return false;
            }

            if (hashBytes.Length != expectedHashLen)
                return false;

            blockHashes.Add(hashBytes);
        }

        if (blockHashes.Count != expectedBlockCount)
            return false;

        parsed = new AppxBlockMapFile(normalizedPath, declaredSize, blockHashes);
        return true;
    }

    private static async Task<(bool Matched, long BytesRead)> VerifyEntryBlockHashesAsync(
        ZipArchiveEntry entry,
        long declaredSize,
        HashAlgorithmName hashAlgorithm,
        List<byte[]> expectedBlockHashes,
        long alreadyVerifiedBytes,
        CancellationToken cancellationToken)
    {
        if (declaredSize > ZipSafetyGuard.DefaultMaxTotalUncompressedBytes - alreadyVerifiedBytes)
            return (false, 0);

        var buffer = ArrayPool<byte>.Shared.Rent(AppxBlockSizeBytes);
        try
        {
            await using var stream = await entry.OpenAsync(cancellationToken);
            long totalRead = 0;

            for (var i = 0; i < expectedBlockHashes.Count; i++)
            {
                var remaining = declaredSize - totalRead;
                var expectedChunkLen = (int)Math.Min(AppxBlockSizeBytes, remaining);
                var read = await ReadExactOrEofAsync(stream, buffer, expectedChunkLen, cancellationToken);
                if (read != expectedChunkLen)
                    return (false, totalRead);

                var actualHash = ComputeBlockHash(hashAlgorithm, buffer.AsSpan(0, read));
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedBlockHashes[i]))
                    return (false, totalRead);

                totalRead += read;
            }

            // Ensure no unexpected trailing uncompressed bytes exist past declaredSize.
            var extraByte = await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken);
            return extraByte == 0 && totalRead == declaredSize ? (true, totalRead) : (false, totalRead);
        }
        catch (InvalidDataException)
        {
            return (false, 0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<int> ReadExactOrEofAsync(
        Stream stream,
        byte[] buffer,
        int targetBytes,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < targetBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, targetBytes - total), cancellationToken);
            if (read <= 0)
                break;

            total += read;
        }

        return total;
    }

    private static Dictionary<string, ZipArchiveEntry> BuildArchiveEntryMap(ZipArchive archive)
    {
        var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
                continue;

            var normalized = ZipSafetyGuard.ValidateAndNormalizeEntryPath(entry.FullName);
            map[normalized] = entry;
        }

        return map;
    }

    private static HashAlgorithmName? MapBlockMapHashMethod(string? uri) =>
        uri?.Trim().ToLowerInvariant() switch
        {
            "http://www.w3.org/2001/04/xmlenc#sha256" => HashAlgorithmName.SHA256,
            "http://www.w3.org/2001/04/xmlenc#sha384" => HashAlgorithmName.SHA384,
            "http://www.w3.org/2001/04/xmlenc#sha512" => HashAlgorithmName.SHA512,
            _ => null,
        };

    private static int GetHashByteLength(HashAlgorithmName alg) =>
        alg == HashAlgorithmName.SHA256 ? 32
        : alg == HashAlgorithmName.SHA384 ? 48
        : 64;

    private static byte[] ComputeBlockHash(HashAlgorithmName alg, ReadOnlySpan<byte> data) =>
        alg == HashAlgorithmName.SHA256 ? SHA256.HashData(data)
        : alg == HashAlgorithmName.SHA384 ? SHA384.HashData(data)
        : SHA512.HashData(data);

    private static XmlReaderSettings CreateHardenedXmlSettings(long maxCharacters) =>
        new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maxCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };

    private sealed record AppxBlockMapFile(string NormalizedPath, long DeclaredSize, List<byte[]> BlockHashes);

    private static void ParseAppxManifest(
        byte[] manifestBytes,
        out string? productName,
        out string? publisherDisplay,
        out string? productVersion,
        out string? architecture,
        out string? packageFamilyName,
        out string? logoPath)
    {
        productName = null;
        publisherDisplay = null;
        productVersion = null;
        architecture = null;
        packageFamilyName = null;
        logoPath = null;

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxManifestBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };

        using var ms = new MemoryStream(manifestBytes);
        using var reader = XmlReader.Create(ms, settings);
        var doc = XDocument.Load(reader);
        var root = doc.Root;
        if (root is null)
            return;

        var identity = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Identity");
        if (identity is not null)
        {
            ApplyIdentityElement(
                identity,
                out productName,
                out publisherDisplay,
                out productVersion,
                out architecture,
                out packageFamilyName);
        }

        var properties = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties");
        if (properties is not null)
            ApplyPropertiesElement(properties, ref productName, ref publisherDisplay, out logoPath);

        architecture ??= ResolveBundleArchitecture(root);
    }

    private static void ApplyIdentityElement(
        XElement identity,
        out string? productName,
        out string? publisherDisplay,
        out string? productVersion,
        out string? architecture,
        out string? packageFamilyName)
    {
        var identityName = identity.Attribute("Name")?.Value.Trim();
        var identityPublisher = identity.Attribute("Publisher")?.Value.Trim();
        productVersion = identity.Attribute("Version")?.Value.Trim();
        architecture = NormalizeArchitecture(identity.Attribute("ProcessorArchitecture")?.Value);
        packageFamilyName = !string.IsNullOrWhiteSpace(identityName) && !string.IsNullOrWhiteSpace(identityPublisher)
            ? $"{identityName}_{ComputePublisherId(identityPublisher)}"
            : null;
        productName = identityName;
        publisherDisplay = ExtractCnFromDn(identityPublisher);
    }

    private static void ApplyPropertiesElement(
        XElement properties,
        ref string? productName,
        ref string? publisherDisplay,
        out string? logoPath)
    {
        var displayName = properties.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value.Trim();
        var pubDisplay = properties.Elements().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value
            .Trim();
        logoPath = properties.Elements().FirstOrDefault(e => e.Name.LocalName == "Logo")?.Value.Trim();

        if (IsLiteralManifestText(displayName))
            productName = displayName;

        if (IsLiteralManifestText(pubDisplay))
            publisherDisplay = pubDisplay;
    }

    private static bool IsLiteralManifestText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveBundleArchitecture(XElement root)
    {
        var packagesEl = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Packages");
        var pkgArchs = (packagesEl?.Elements() ?? [])
            .Where(e => e.Name.LocalName == "Package" &&
                        string.Equals(e.Attribute("Type")?.Value, "application", StringComparison.OrdinalIgnoreCase))
            .Select(e => NormalizeArchitecture(e.Attribute("Architecture")?.Value))
            .Where(a => a is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return pkgArchs.Length switch
        {
            1 => pkgArchs[0],
            > 1 => "neutral",
            _ => null,
        };
    }

    private static async Task<byte[]?> TryExtractLogoPngAsync(
        ZipArchive archive,
        string? declaredLogoPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(declaredLogoPath))
            return null;

        var normalized = declaredLogoPath.Replace('\\', '/').TrimStart('/');
        var exact = FindEntry(archive, normalized);
        if (exact is not null)
        {
            var bytes = await TryReadPngEntryAsync(exact, cancellationToken);
            if (bytes is not null)
                return bytes;
        }

        // MSIX often stores scaled assets like Assets/StoreLogo.scale-200.png instead of Assets/StoreLogo.png.
        var dir = Path.GetDirectoryName(normalized)?.Replace('\\', '/') ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(normalized);
        var candidates = archive.Entries
            .Where(e => e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                        e.Length is > 8 and <= MaxLogoBytes)
            .Where(e =>
            {
                var p = e.FullName.Replace('\\', '/');
                var pDir = Path.GetDirectoryName(p)?.Replace('\\', '/') ?? string.Empty;
                var pName = Path.GetFileNameWithoutExtension(p);
                return string.Equals(pDir, dir, StringComparison.OrdinalIgnoreCase) &&
                       (string.Equals(pName, stem, StringComparison.OrdinalIgnoreCase) ||
                        pName.StartsWith($"{stem}.", StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(e => e.Length);

        foreach (var candidate in candidates)
        {
            var bytes = await TryReadPngEntryAsync(candidate, cancellationToken);
            if (bytes is not null)
                return bytes;
        }

        return null;
    }

    private static async Task<byte[]?> TryReadPngEntryAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Length is <= 8 or > MaxLogoBytes)
            return null;

        var bytes = await ZipSafetyGuard.ReadEntryBytesBoundedAsync(entry, MaxLogoBytes, cancellationToken);
        return bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(PngMagic) ? bytes : null;
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string path)
    {
        var normalizedTarget = path.Replace('\\', '/');
        return archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), normalizedTarget, StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizeArchitecture(string? arch) =>
        arch?.Trim().ToLowerInvariant() switch
        {
            "x64" or "amd64" => "x64",
            "x86" or "i386" => "x86",
            "arm64" => "arm64",
            "arm" => "arm",
            "neutral" => "neutral",
            _ => null,
        };

    internal static string? ExtractCnFromDn(string? dn)
    {
        if (string.IsNullOrWhiteSpace(dn))
            return null;

        // Quote-aware RDN splitter so CN="Contoso, Inc." is preserved intact.
        var parts = SplitDistinguishedName(dn);
        var cn = parts.FirstOrDefault(p => p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase));
        if (cn is null)
            return dn;

        return cn[3..].Trim().Trim('"').Replace("\"\"", "\"", StringComparison.Ordinal).Trim();
    }

    private static List<string> SplitDistinguishedName(string dn)
    {
        var parts = new List<string>();
        var sb = new StringBuilder(dn.Length);
        var inQuotes = false;
        var escaped = false;

        foreach (var ch in dn)
        {
            if (escaped)
            {
                sb.Append(ch);
                escaped = false;
                continue;
            }

            if (ch == '\\')
            {
                escaped = true;
                continue;
            }

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                sb.Append(ch);
                continue;
            }

            if (ch == ',' && !inQuotes)
            {
                parts.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }

            sb.Append(ch);
        }

        if (sb.Length > 0)
            parts.Add(sb.ToString().Trim());

        return parts;
    }
}
