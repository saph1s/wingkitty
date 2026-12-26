using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Storage;

public sealed class PayloadTooLargeException(string message) : Exception(message);

/// <summary>
/// Wraps a read stream and throws <see cref="PayloadTooLargeException"/> if more than
/// <paramref name="maxBytes"/> are read (enforces chunk limits even under Transfer-Encoding: chunked).
/// </summary>
public sealed class BoundedInputStream(Stream inner, long maxBytes) : Stream
{
    private long _totalRead;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _totalRead;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        AccountBytes(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        AccountBytes(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void AccountBytes(int read)
    {
        _totalRead += read;
        if (_totalRead > maxBytes)
            throw new PayloadTooLargeException($"Chunk size exceeds maximum allowed limit of {maxBytes} bytes.");
    }
}

public sealed record StoredBlobResult(
    string Sha256,
    string Sha512,
    long SizeBytes,
    string StorageKey,
    BlobStorageProvider Provider);

public sealed record MultipartInitResult(
    string UploadId,
    string TempStorageKey);

public sealed record MultipartPartResult(
    int PartNumber,
    string ETag,
    long SizeBytes);

public sealed class BlobReadResult(
    Stream stream,
    long totalSizeBytes,
    long? rangeStart,
    long? rangeEnd,
    bool isPartial,
    IDisposable? owner = null) : IAsyncDisposable, IDisposable
{
    public Stream Stream { get; } = stream;
    public long TotalSizeBytes { get; } = totalSizeBytes;
    public long? RangeStart { get; } = rangeStart;
    public long? RangeEnd { get; } = rangeEnd;
    public bool IsPartial { get; } = isPartial;

    public long ContentLength =>
        IsPartial && RangeStart.HasValue && RangeEnd.HasValue
            ? RangeEnd.Value - RangeStart.Value + 1
            : TotalSizeBytes;

    public void Dispose()
    {
        Stream.Dispose();
        owner?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        owner?.Dispose();
    }
}

public static class BlobStorageKey
{
    public static string ForSha256(string sha256)
    {
        var normalized = NormalizeSha256(sha256);
        return $"{normalized[..2]}/{normalized[2..4]}/{normalized}";
    }

    public static string ForTempUpload(Guid sessionId) => $".uploads/{sessionId:N}";

    public static string NormalizeSha256(string sha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        var trimmed = sha256.Trim().ToLowerInvariant();
        if (!IsValidSha256(trimmed))
            throw new ArgumentException("Expected a 64-character lowercase hexadecimal SHA-256 hash.", nameof(sha256));

        return trimmed;
    }

    public static bool IsValidSha256(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
            return false;

        foreach (var ch in value)
        {
            var isHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
            if (!isHex)
                return false;
        }

        return true;
    }

    public static string SanitizeFileName(string? fileName, string fallback = "installer.bin")
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return fallback;

        var leaf = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(leaf) || leaf is "." or "..")
            return fallback;

        Span<char> buffer = leaf.Length <= 255 ? stackalloc char[leaf.Length] : new char[255];
        var len = 0;
        foreach (var ch in leaf)
        {
            if (len >= buffer.Length)
                break;

            if (char.IsControl(ch) || ch is '/' or '\\' or '"' or ';' or '\r' or '\n')
                buffer[len++] = '_';
            else
                buffer[len++] = ch;
        }

        var result = new string(buffer[..len]).Trim();
        return string.IsNullOrEmpty(result) ? fallback : result;
    }
}

public interface IBlobStore
{
    BlobStorageProvider Provider { get; }

    Task<StoredBlobResult> PutAsync(
        Stream content,
        string fileName,
        string contentType,
        CancellationToken cancellationToken = default);

    Task<Stream?> OpenReadAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task<BlobReadResult?> OpenReadRangeAsync(
        string storageKey,
        long? rangeStart,
        long? rangeEnd,
        CancellationToken cancellationToken = default);

    string? TryGetLocalFilePath(string storageKey);

    Task<bool> ExistsAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

    Task<string?> TryCreatePresignedDownloadUrlAsync(
        string storageKey,
        string downloadFileName,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    Task<MultipartInitResult> InitiateMultipartUploadAsync(
        string tempKey,
        string contentType,
        CancellationToken cancellationToken = default);

    Task<MultipartPartResult> UploadPartAsync(
        string tempKey,
        string uploadId,
        int partNumber,
        Stream content,
        long? contentLength,
        CancellationToken cancellationToken = default);

    Task<StoredBlobResult> CompleteMultipartUploadAsync(
        string tempKey,
        string uploadId,
        IReadOnlyList<MultipartPartResult> parts,
        string fileName,
        string contentType,
        CancellationToken cancellationToken = default);

    Task AbortMultipartUploadAsync(
        string tempKey,
        string uploadId,
        CancellationToken cancellationToken = default);
}
