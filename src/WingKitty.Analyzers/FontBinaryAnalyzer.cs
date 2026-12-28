using System.Buffers.Binary;
using System.Text;

namespace WingKitty.Analyzers;

/// <summary>
/// Pure C# OpenType / TrueType (<c>.ttf</c>, <c>.otf</c>) font analyzer reading the SFNT <c>name</c>
/// table for WinGet v1.12+ <c>InstallerType: font</c> packages.
/// </summary>
public sealed class FontBinaryAnalyzer : IBinaryAnalyzer
{
    private const int MaxNameTableBytes = 2 * 1024 * 1024;

    public bool CanAnalyze(string fileName) =>
        fileName.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".otf", StringComparison.OrdinalIgnoreCase);

    public async Task<BinaryAnalysisResult> AnalyzeAsync(
        string filePath,
        string originalFileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var names = await ReadNameTableAsync(stream, cancellationToken);

        names.TryGetValue(16, out var preferredFamily);
        names.TryGetValue(1, out var family);
        names.TryGetValue(4, out var fullName);
        names.TryGetValue(8, out var manufacturer);
        names.TryGetValue(9, out var designer);
        names.TryGetValue(5, out var versionRaw);

        var productName = FirstNonEmpty(preferredFamily, fullName, family,
            Path.GetFileNameWithoutExtension(originalFileName));
        var publisher = FirstNonEmpty(manufacturer, designer);
        var version = NormalizeFontVersion(versionRaw);

        return new BinaryAnalysisResult(
            DetectedInstallerType: "font",
            DetectedArchitecture: "neutral",
            ProductName: productName,
            Publisher: publisher,
            ProductVersion: version,
            ProductCode: null,
            UpgradeCode: null,
            PackageFamilyName: null,
            NestedInstallerType: null,
            NestedRelativePaths: null,
            Authenticode: null,
            ExtractedIconPng: null);
    }

    internal static async Task<Dictionary<ushort, string>> ReadNameTableAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<ushort, string>();
        if (!stream.CanSeek || stream.Length < 12)
            return result;

        stream.Position = 0;

        var header = new byte[12];
        if (!await ReadExactAsync(stream, header, cancellationToken))
            return result;

        var sfntVersion = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
        // Valid SFNT signatures: TrueType (0x00010000 / 'true') or OpenType CFF ('OTTO').
        if (sfntVersion is not (0x00010000u or 0x4F54544Fu or 0x74727565u) || numTables is 0 or > 256)
            return result;

        var dirBytes = new byte[numTables * 16];
        if (!await ReadExactAsync(stream, dirBytes, cancellationToken))
            return result;

        if (!TryLocateNameTable(dirBytes, numTables, stream.Length, out var nameOffset, out var nameLength))
            return result;

        stream.Position = nameOffset;
        var table = new byte[nameLength];
        if (!await ReadExactAsync(stream, table, cancellationToken))
            return result;

        ParseNameTableRecords(table, result);
        return result;
    }

    private static bool TryLocateNameTable(
        byte[] dirBytes,
        ushort numTables,
        long streamLength,
        out uint nameOffset,
        out uint nameLength)
    {
        nameOffset = 0;
        nameLength = 0;

        for (var i = 0; i < numTables; i++)
        {
            var entry = dirBytes.AsSpan(i * 16, 16);
            if (!entry[..4].SequenceEqual("name"u8))
                continue;

            nameOffset = BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(8, 4));
            nameLength = BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(12, 4));
            return nameLength is >= 6 and <= MaxNameTableBytes && (long)nameOffset + nameLength <= streamLength;
        }

        return false;
    }

    private static void ParseNameTableRecords(byte[] table, Dictionary<ushort, string> result)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(2, 2));
        var stringOffset = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4, 2));
        if (6 + count * 12 > table.Length || stringOffset >= table.Length)
            return;

        var priorities = new Dictionary<ushort, int>();
        for (var i = 0; i < count; i++)
            TryReadNameRecord(table, 6 + i * 12, stringOffset, result, priorities);
    }

    private static void TryReadNameRecord(
        byte[] table,
        int recordOffset,
        ushort stringOffset,
        Dictionary<ushort, string> result,
        Dictionary<ushort, int> priorities)
    {
        var rec = table.AsSpan(recordOffset, 12);
        var platformId = BinaryPrimitives.ReadUInt16BigEndian(rec[..2]);
        var encodingId = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(2, 2));
        var languageId = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(4, 2));
        var nameId = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(6, 2));
        var strLen = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(8, 2));
        var strRelOffset = BinaryPrimitives.ReadUInt16BigEndian(rec.Slice(10, 2));

        var start = stringOffset + strRelOffset;
        var priority = ScorePlatform(platformId, encodingId, languageId);
        if (strLen == 0 || start + strLen > table.Length || priority <= 0)
            return;

        if (priorities.TryGetValue(nameId, out var existingPriority) && existingPriority >= priority)
            return;

        var text = DecodeNameString(table.AsSpan(start, strLen), platformId);
        if (string.IsNullOrWhiteSpace(text))
            return;

        result[nameId] = text.Trim();
        priorities[nameId] = priority;
    }

    private static int ScorePlatform(ushort platformId, ushort encodingId, ushort languageId) =>
        (platformId, encodingId, languageId) switch
        {
            (3, 1 or 10, 0x0409) => 4, // Windows Unicode US English
            (3, 1 or 10, _) => 3, // Windows Unicode other locale
            (0, _, _) => 2, // Unicode platform
            (1, 0, 0) => 1, // Mac Roman English
            _ => 0,
        };

    private static string DecodeNameString(ReadOnlySpan<byte> bytes, ushort platformId) =>
        platformId is 0 or 3
            ? Encoding.BigEndianUnicode.GetString(bytes)
            : Encoding.Latin1.GetString(bytes);

    private static string? NormalizeFontVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("Version ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["Version ".Length..].Trim();

        var firstToken = trimmed.Split([';', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(firstToken) ? null : firstToken;
    }

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim();

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
            if (read <= 0)
                return false;

            total += read;
        }

        return true;
    }
}
