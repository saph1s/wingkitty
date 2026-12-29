using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace WingKitty.Analyzers;

/// <summary>
/// Bounded OLE2 / Compound File Binary Format (MS-CFB) reader used on Linux to extract
/// the root <c>\u0005DigitalSignature</c> PKCS#7 Authenticode stream from <c>.msi</c> installers
/// and compute the Microsoft Authenticode MSI content digest over the sorted OLE storage tree.
/// </summary>
internal static class CompoundFileSignatureReader
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint FreeSect = 0xFFFFFFFF;
    private const uint MaxRegSect = 0xFFFFFFFA;
    private const uint NoStream = 0xFFFFFFFF;
    private const int MaxSignatureStreamBytes = 4 * 1024 * 1024;
    private const int MaxDirectoryEntries = 16_384;
    private const int MaxFatSectorsCap = 16_384; // 64 MiB max FAT for up to 64 GiB CFBF v4
    private const long MaxHashedBytes = 4L * 1024 * 1024 * 1024;
    private const string DigitalSignatureStreamName = "\u0005DigitalSignature";
    private const string ExtendedSignatureStreamName = "\u0005MsiDigitalSignatureEx";

    private static ReadOnlySpan<byte> CfbMagic => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    internal sealed record MsiSignatureContext(
        byte[] Pkcs7Bytes,
        bool HasExtendedSignature,
        Func<HashAlgorithmName, byte[]?> ComputeDigest);

    public static byte[]? TryReadDigitalSignatureStream(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var parsed = TryParseCompoundFile(stream);
            return parsed?.SignatureBytes;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool TryVerifyMsiAuthenticode(
        string filePath,
        out byte[]? pkcs7Bytes,
        Func<byte[], HashAlgorithmName?> extractDigestAlgorithm,
        Func<byte[], byte[]?> extractExpectedDigest)
    {
        pkcs7Bytes = null;
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var parsed = TryParseCompoundFile(stream);
            if (parsed?.SignatureBytes is not { Length: > 0 } sigBytes)
                return false;

            pkcs7Bytes = sigBytes;
            var alg = extractDigestAlgorithm(sigBytes);
            var expected = extractExpectedDigest(sigBytes);
            if (alg is null || expected is null || expected.Length == 0)
                return false;

            // Standard MS-CFB MSI Authenticode digest (and extended MsiDigitalSignatureEx variant if present).
            if (parsed.ExtendedSignatureFlags is { Length: >= 4 } extFlags)
            {
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(extFlags);
                var extDigest = ComputeMsiDigest(stream, parsed, alg.Value, extendedFlags: flags);
                if (extDigest is not null && CryptographicOperations.FixedTimeEquals(extDigest, expected))
                    return true;
            }

            var standardDigest = ComputeMsiDigest(stream, parsed, alg.Value, extendedFlags: null);
            return standardDigest is not null && CryptographicOperations.FixedTimeEquals(standardDigest, expected);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static ParsedCfb? TryParseCompoundFile(Stream stream)
    {
        var headerInfo = TryReadCfbHeader(stream);
        if (headerInfo is null)
            return null;

        var fat = ReadFatTable(stream, headerInfo.FatSectors, headerInfo.SectorSize);
        var entries = TryReadDirectoryEntries(stream, fat, headerInfo);
        if (entries is null)
            return null;

        var root = entries[0];
        var rootChildren = CollectDirectChildren(entries, root.ChildId);
        var sigEntry = FindStreamByName(rootChildren, DigitalSignatureStreamName);
        if (sigEntry is null || sigEntry.Size is <= 0 or > MaxSignatureStreamBytes || sigEntry.StartSector > MaxRegSect)
            return null;

        var miniState = new MiniStreamState();
        var sigBytes = ReadCfbEntryStream(stream, headerInfo, fat, root, sigEntry, miniState);
        if (sigBytes is null)
            return null;

        var extEntry = FindStreamByName(rootChildren, ExtendedSignatureStreamName);
        var extBytes = extEntry is { Size: >= 4 and <= 1024 }
            ? ReadCfbEntryStream(stream, headerInfo, fat, root, extEntry, miniState)
            : null;

        // Always load the MiniStream when the root storage declares one so ComputeMsiDigest can hash
        // small (<4 KiB) MSI table/metadata streams even when \x05DigitalSignature itself is >= 4 KiB.
        if (miniState.MiniStream is null &&
            root.StartSector <= MaxRegSect &&
            root.Size is > 0 and <= 64 * 1024 * 1024 &&
            headerInfo.FirstMiniFatSector <= MaxRegSect)
        {
            EnsureMiniStreamLoaded(stream, headerInfo, fat, root, miniState);
        }

        return new ParsedCfb(
            headerInfo.SectorSize,
            headerInfo.MiniSectorSize,
            headerInfo.MiniStreamCutoff,
            fat,
            miniState.MiniFat,
            miniState.MiniStream,
            entries,
            sigBytes,
            extBytes);
    }

    private static CfbHeaderInfo? TryReadCfbHeader(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < 512)
            return null;

        Span<byte> header = stackalloc byte[512];
        stream.Position = 0;
        if (!ReadExactBytes(stream, header) || !header[..8].SequenceEqual(CfbMagic))
            return null;

        var sectorShift = BinaryPrimitives.ReadUInt16LittleEndian(header[30..32]);
        var miniSectorShift = BinaryPrimitives.ReadUInt16LittleEndian(header[32..34]);
        if (sectorShift is not (9 or 12) || miniSectorShift is < 4 or > 12)
            return null;

        var sectorSize = 1 << sectorShift;
        var numFatSectors = BinaryPrimitives.ReadUInt32LittleEndian(header[44..48]);
        var totalFileSectors = (uint)Math.Min(uint.MaxValue, Math.Max(0L, (stream.Length - 512) / sectorSize) + 1);
        var maxFatSectors = (int)Math.Min(Math.Min((long)numFatSectors, totalFileSectors), MaxFatSectorsCap);
        if (maxFatSectors <= 0)
            return null;

        var fatSectors = ReadFatSectorList(
            stream,
            header,
            sectorSize,
            totalFileSectors,
            BinaryPrimitives.ReadUInt32LittleEndian(header[68..72]),
            BinaryPrimitives.ReadUInt32LittleEndian(header[72..76]),
            maxFatSectors);
        if (fatSectors.Count == 0)
            return null;

        return new CfbHeaderInfo(
            sectorShift,
            sectorSize,
            1 << miniSectorShift,
            BinaryPrimitives.ReadUInt32LittleEndian(header[48..52]),
            BinaryPrimitives.ReadUInt32LittleEndian(header[56..60]),
            BinaryPrimitives.ReadUInt32LittleEndian(header[60..64]),
            fatSectors);
    }

    private static CfbDirEntry[]? TryReadDirectoryEntries(Stream stream, uint[] fat, CfbHeaderInfo headerInfo)
    {
        var dirBytes = ReadRegularStreamBounded(
            stream, fat, headerInfo.FirstDirSector, headerInfo.SectorSize, MaxDirectoryEntries * 128);
        if (dirBytes is null || dirBytes.Length < 128)
            return null;

        var entries = ParseDirectoryEntries(dirBytes, headerInfo.SectorShift);
        return entries.Length > 0 && entries[0].ObjectType == 5 ? entries : null;
    }

    private static CfbDirEntry? FindStreamByName(List<CfbDirEntry> children, string streamName) =>
        children.FirstOrDefault(e =>
            e.ObjectType == 2 && string.Equals(e.Name, streamName, StringComparison.Ordinal));

    private static byte[]? ReadCfbEntryStream(
        Stream stream,
        CfbHeaderInfo headerInfo,
        uint[] fat,
        CfbDirEntry root,
        CfbDirEntry entry,
        MiniStreamState miniState)
    {
        if (entry.Size < 0)
            return null;

        if (entry.Size == 0)
            return [];

        if (entry.Size >= headerInfo.MiniStreamCutoff)
            return ReadRegularStreamExact(stream, fat, entry.StartSector, headerInfo.SectorSize, (int)entry.Size);

        if (!EnsureMiniStreamLoaded(stream, headerInfo, fat, root, miniState))
            return null;

        return ReadMiniStream(
            miniState.MiniStream!, miniState.MiniFat, entry.StartSector, headerInfo.MiniSectorSize, (int)entry.Size);
    }

    private static bool EnsureMiniStreamLoaded(
        Stream stream,
        CfbHeaderInfo headerInfo,
        uint[] fat,
        CfbDirEntry root,
        MiniStreamState miniState)
    {
        if (miniState.MiniStream is not null)
            return true;

        if (root.StartSector > MaxRegSect || root.Size is <= 0 or > 64 * 1024 * 1024)
            return false;

        miniState.MiniFat = ReadMiniFat(stream, fat, headerInfo.FirstMiniFatSector, headerInfo.SectorSize);
        miniState.MiniStream = ReadRegularStreamExact(
            stream, fat, root.StartSector, headerInfo.SectorSize, (int)root.Size);
        return miniState.MiniFat.Length > 0 && miniState.MiniStream is not null;
    }

    private static byte[]? ComputeMsiDigest(
        Stream stream,
        ParsedCfb cfb,
        HashAlgorithmName algorithm,
        uint? extendedFlags)
    {
        using var hasher = IncrementalHash.CreateHash(algorithm);
        long hashedBytes = 0;

        if (extendedFlags.HasValue)
        {
            // MsiDigitalSignatureEx pre-hashes directory metadata (entry names / CLSIDs / flags)
            // before the standard MS-CFB content tree.
            var metaOk = HashExtendedMetadata(cfb.Entries, cfb.Entries[0], hasher, extendedFlags.Value,
                new HashSet<int>());
            if (!metaOk)
                return null;
        }

        if (!HashStorageRecursive(stream, cfb, cfb.Entries[0], hasher, ref hashedBytes, new HashSet<int>()))
            return null;

        return hasher.GetHashAndReset();
    }

    private static bool HashExtendedMetadata(
        CfbDirEntry[] entries,
        CfbDirEntry storage,
        IncrementalHash hasher,
        uint flags,
        HashSet<int> visited)
    {
        if (!visited.Add(storage.Index))
            return false;

        // Per MS-CFB / MsiDigitalSignatureEx: hash non-empty entry metadata according to bitmask flags.
        var children = CollectDirectChildren(entries, storage.ChildId)
            .Where(c => !IsSignatureStream(c.Name))
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ToArray();

        Span<byte> sizeBuf = stackalloc byte[8];
        foreach (var child in children)
        {
            if (child.ObjectType == 1)
            {
                if (!HashExtendedMetadata(entries, child, hasher, flags, visited))
                    return false;
            }

            if ((flags & 0x01) != 0)
            {
                var nameBytes = Encoding.Unicode.GetBytes(child.Name);
                hasher.AppendData(nameBytes);
            }

            if ((flags & 0x02) != 0)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(sizeBuf, (ulong)Math.Max(0L, child.Size));
                hasher.AppendData(sizeBuf);
            }
        }

        return true;
    }

    private static bool HashStorageRecursive(
        Stream stream,
        ParsedCfb cfb,
        CfbDirEntry storage,
        IncrementalHash hasher,
        ref long hashedBytes,
        HashSet<int> visited)
    {
        if (!visited.Add(storage.Index))
            return false;

        var children = CollectDirectChildren(cfb.Entries, storage.ChildId)
            .Where(c => !IsSignatureStream(c.Name))
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .ToArray();

        foreach (var child in children)
        {
            if (child.ObjectType == 1)
            {
                if (!HashStorageRecursive(stream, cfb, child, hasher, ref hashedBytes, visited))
                    return false;
            }
            else if (child.ObjectType == 2)
            {
                if (!HashStreamEntry(stream, cfb, child, hasher, ref hashedBytes))
                    return false;
            }
        }

        hasher.AppendData(storage.Clsid);
        return true;
    }

    private static bool HashStreamEntry(
        Stream stream,
        ParsedCfb cfb,
        CfbDirEntry entry,
        IncrementalHash hasher,
        ref long hashedBytes)
    {
        if (entry.Size < 0)
            return false;

        if (entry.Size == 0)
            return true;

        if (entry.Size > MaxHashedBytes - hashedBytes)
            return false;

        hashedBytes += entry.Size;

        if (entry.Size < cfb.MiniStreamCutoff)
        {
            if (cfb.MiniStream is null || cfb.MiniFat.Length == 0)
                return false;

            var miniBytes = ReadMiniStream(cfb.MiniStream, cfb.MiniFat, entry.StartSector, cfb.MiniSectorSize,
                (int)entry.Size);
            if (miniBytes is null)
                return false;

            hasher.AppendData(miniBytes);
            return true;
        }

        var remaining = entry.Size;
        var current = entry.StartSector;
        var visited = new HashSet<uint>();
        var buf = new byte[cfb.SectorSize];

        while (remaining > 0 && current <= MaxRegSect && current < cfb.Fat.Length && visited.Add(current))
        {
            if (!TryReadSector(stream, current, cfb.SectorSize, buf))
                return false;

            var toHash = (int)Math.Min(cfb.SectorSize, remaining);
            hasher.AppendData(buf.AsSpan(0, toHash));
            remaining -= toHash;
            current = cfb.Fat[current];
            if (current is EndOfChain or FreeSect)
                break;
        }

        return remaining == 0;
    }

    private static bool IsSignatureStream(string name) =>
        string.Equals(name, DigitalSignatureStreamName, StringComparison.Ordinal) ||
        string.Equals(name, ExtendedSignatureStreamName, StringComparison.Ordinal);

    private static CfbDirEntry[] ParseDirectoryEntries(byte[] dirBytes, ushort sectorShift)
    {
        var count = Math.Min(dirBytes.Length / 128, MaxDirectoryEntries);
        var list = new CfbDirEntry[count];
        for (var i = 0; i < count; i++)
        {
            var span = dirBytes.AsSpan(i * 128, 128);
            var objectType = span[66];
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(span[64..66]);
            var name = objectType != 0 && nameLen is >= 2 and <= 64 && (nameLen & 1) == 0
                ? Encoding.Unicode.GetString(span[..(nameLen - 2)])
                : string.Empty;

            var leftId = BinaryPrimitives.ReadUInt32LittleEndian(span[68..72]);
            var rightId = BinaryPrimitives.ReadUInt32LittleEndian(span[72..76]);
            var childId = BinaryPrimitives.ReadUInt32LittleEndian(span[76..80]);
            var clsid = span[80..96].ToArray();
            var startSector = BinaryPrimitives.ReadUInt32LittleEndian(span[116..120]);
            long size;
            if (sectorShift == 9)
            {
                size = BinaryPrimitives.ReadUInt32LittleEndian(span[120..124]);
            }
            else
            {
                var rawSize = BinaryPrimitives.ReadUInt64LittleEndian(span[120..128]);
                size = rawSize > MaxHashedBytes ? -1L : (long)rawSize;
            }

            list[i] = new CfbDirEntry(i, objectType, name, leftId, rightId, childId, clsid, startSector, size);
        }

        return list;
    }

    private static List<CfbDirEntry> CollectDirectChildren(CfbDirEntry[] entries, uint rootChildId)
    {
        var result = new List<CfbDirEntry>();
        if (rootChildId == NoStream || rootChildId >= entries.Length)
            return result;

        var stack = new Stack<uint>();
        var visited = new HashSet<uint>();
        stack.Push(rootChildId);

        while (stack.Count > 0 && visited.Count < MaxDirectoryEntries)
        {
            var id = stack.Pop();
            if (id == NoStream || id >= entries.Length || !visited.Add(id))
                continue;

            var entry = entries[id];
            if (entry.ObjectType != 0)
                result.Add(entry);

            if (entry.LeftSiblingId != NoStream)
                stack.Push(entry.LeftSiblingId);
            if (entry.RightSiblingId != NoStream)
                stack.Push(entry.RightSiblingId);
        }

        return result;
    }

    private static List<uint> ReadFatSectorList(
        Stream stream,
        ReadOnlySpan<byte> header,
        int sectorSize,
        uint totalFileSectors,
        uint firstDifatSector,
        uint numDifatSectors,
        int maxFatSectors)
    {
        var result = new List<uint>(Math.Min(maxFatSectors, 128));
        var seenFat = new HashSet<uint>();

        void TryAddFatSector(uint sector)
        {
            if (result.Count < maxFatSectors &&
                sector <= MaxRegSect &&
                sector < totalFileSectors &&
                seenFat.Add(sector))
            {
                result.Add(sector);
            }
        }

        for (var i = 0; i < 109 && result.Count < maxFatSectors; i++)
            TryAddFatSector(BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(76 + i * 4, 4)));

        var current = firstDifatSector;
        var visitedDifat = new HashSet<uint>();
        var difatBuf = new byte[sectorSize];
        var maxDifat = Math.Min(numDifatSectors, 1024u);

        for (var d = 0;
             d < maxDifat && result.Count < maxFatSectors && current <= MaxRegSect && visitedDifat.Add(current);
             d++)
        {
            if (!TryReadSector(stream, current, sectorSize, difatBuf))
                break;

            var entriesPerSector = (sectorSize / 4) - 1;
            for (var i = 0; i < entriesPerSector && result.Count < maxFatSectors; i++)
                TryAddFatSector(BinaryPrimitives.ReadUInt32LittleEndian(difatBuf.AsSpan(i * 4, 4)));

            current = BinaryPrimitives.ReadUInt32LittleEndian(difatBuf.AsSpan(entriesPerSector * 4, 4));
        }

        return result;
    }

    private static uint[] ReadFatTable(Stream stream, List<uint> fatSectors, int sectorSize)
    {
        var intsPerSector = sectorSize / 4;
        var fat = new uint[fatSectors.Count * intsPerSector];
        Array.Fill(fat, FreeSect);
        var buf = new byte[sectorSize];

        for (var s = 0; s < fatSectors.Count; s++)
        {
            if (!TryReadSector(stream, fatSectors[s], sectorSize, buf))
                break;

            for (var i = 0; i < intsPerSector; i++)
                fat[s * intsPerSector + i] = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i * 4, 4));
        }

        return fat;
    }

    private static uint[] ReadMiniFat(Stream stream, uint[] fat, uint firstMiniFatSector, int sectorSize)
    {
        if (firstMiniFatSector > MaxRegSect)
            return [];

        var bytes = ReadRegularStreamBounded(stream, fat, firstMiniFatSector, sectorSize, 4 * 1024 * 1024);
        if (bytes is null || bytes.Length < 4)
            return [];

        var table = new uint[bytes.Length / 4];
        for (var i = 0; i < table.Length; i++)
            table[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4));

        return table;
    }

    private static byte[]? ReadRegularStreamBounded(
        Stream stream,
        uint[] fat,
        uint startSector,
        int sectorSize,
        int maxBytes)
    {
        using var ms = new MemoryStream(Math.Min(maxBytes, 65_536));
        var buf = new byte[sectorSize];
        var current = startSector;
        var visited = new HashSet<uint>();

        while (current <= MaxRegSect && current < fat.Length && visited.Add(current) && ms.Length < maxBytes)
        {
            if (!TryReadSector(stream, current, sectorSize, buf))
                break;

            var toWrite = (int)Math.Min(sectorSize, maxBytes - ms.Length);
            ms.Write(buf, 0, toWrite);
            current = fat[current];
            if (current is EndOfChain or FreeSect)
                break;
        }

        return ms.Length > 0 ? ms.ToArray() : null;
    }

    private static byte[]? ReadRegularStreamExact(
        Stream stream,
        uint[] fat,
        uint startSector,
        int sectorSize,
        int targetSize)
    {
        var bytes = ReadRegularStreamBounded(stream, fat, startSector, sectorSize, targetSize);
        return bytes is not null && bytes.Length == targetSize ? bytes : null;
    }

    private static byte[]? ReadMiniStream(
        byte[] miniStream,
        uint[] miniFat,
        uint startSector,
        int miniSectorSize,
        int targetSize)
    {
        using var ms = new MemoryStream(targetSize);
        var current = startSector;
        var visited = new HashSet<uint>();

        while (current <= MaxRegSect && current < miniFat.Length && visited.Add(current) && ms.Length < targetSize)
        {
            var offset = current * miniSectorSize;
            if (offset < 0 || offset + miniSectorSize > miniStream.Length)
                break;

            var toWrite = (int)Math.Min(miniSectorSize, targetSize - ms.Length);
            ms.Write(miniStream, (int)offset, toWrite);
            current = miniFat[current];
            if (current is EndOfChain or FreeSect)
                break;
        }

        return ms.Length == targetSize ? ms.ToArray() : null;
    }

    private static bool TryReadSector(Stream stream, uint sectorIndex, int sectorSize, byte[] buffer)
    {
        var offset = (sectorIndex + 1L) * sectorSize;
        if (offset < 0 || offset + sectorSize > stream.Length)
            return false;

        stream.Position = offset;
        return ReadExactBytes(stream, buffer.AsSpan(0, sectorSize));
    }

    private static bool ReadExactBytes(Stream stream, Span<byte> destination)
    {
        var read = 0;
        while (read < destination.Length)
        {
            var n = stream.Read(destination[read..]);
            if (n <= 0)
                return false;

            read += n;
        }

        return true;
    }

    private sealed record CfbHeaderInfo(
        ushort SectorShift,
        int SectorSize,
        int MiniSectorSize,
        uint FirstDirSector,
        uint MiniStreamCutoff,
        uint FirstMiniFatSector,
        List<uint> FatSectors);

    private sealed class MiniStreamState
    {
        public uint[] MiniFat { get; set; } = [];
        public byte[]? MiniStream { get; set; }
    }

    private sealed record CfbDirEntry(
        int Index,
        byte ObjectType,
        string Name,
        uint LeftSiblingId,
        uint RightSiblingId,
        uint ChildId,
        byte[] Clsid,
        uint StartSector,
        long Size);

    private sealed record ParsedCfb(
        int SectorSize,
        int MiniSectorSize,
        uint MiniStreamCutoff,
        uint[] Fat,
        uint[] MiniFat,
        byte[]? MiniStream,
        CfbDirEntry[] Entries,
        byte[] SignatureBytes,
        byte[]? ExtendedSignatureFlags);
}
