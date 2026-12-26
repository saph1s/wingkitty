using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Options;

namespace WingKitty.Core.Storage;

/// <summary>
/// Content-addressable local filesystem blob store (<c>ab/cd/{sha256}</c>) with streaming
/// SHA-256 + SHA-512 computation, atomic promotion, multipart chunk assembly, and path-traversal protection.
/// </summary>
public sealed class LocalFsBlobStore : IBlobStore
{
    private const int CopyBufferSize = 81_920;

    private readonly string _rootPath;
    private readonly string _rootWithSeparator;

    public LocalFsBlobStore(IOptions<WingKittyOptions> options)
        : this(options.Value.Storage.LocalPath)
    {
    }

    public LocalFsBlobStore(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _rootPath = Path.GetFullPath(rootPath);
        _rootWithSeparator = _rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? _rootPath
            : _rootPath + Path.DirectorySeparatorChar;
    }

    public BlobStorageProvider Provider => BlobStorageProvider.Local;

    public async Task<StoredBlobResult> PutAsync(
        Stream content,
        string fileName,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        var tempDir = EnsureSubdirectory(".tmp");
        var tempPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}.part");

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        long totalBytes = 0;

        try
        {
            await using (var fs = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             CopyBufferSize,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    int read;
                    while ((read = await content.ReadAsync(buffer.AsMemory(0, CopyBufferSize), cancellationToken)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        sha256.AppendData(buffer, 0, read);
                        sha512.AppendData(buffer, 0, read);
                        totalBytes += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await fs.FlushAsync(cancellationToken);
            }

            var sha256Hex = Convert.ToHexStringLower(sha256.GetHashAndReset());
            var sha512Hex = Convert.ToHexStringLower(sha512.GetHashAndReset());
            var storageKey = BlobStorageKey.ForSha256(sha256Hex);
            PromoteTempFileToCas(tempPath, storageKey);

            return new StoredBlobResult(sha256Hex, sha512Hex, totalBytes, storageKey, BlobStorageProvider.Local);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public Task<Stream?> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        var path = ResolveSafePath(storageKey);
        if (!File.Exists(path))
            return Task.FromResult<Stream?>(null);

        Stream stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<BlobReadResult?> OpenReadRangeAsync(
        string storageKey,
        long? rangeStart,
        long? rangeEnd,
        CancellationToken cancellationToken = default)
    {
        var path = ResolveSafePath(storageKey);
        if (!File.Exists(path))
            return Task.FromResult<BlobReadResult?>(null);

        var fileInfo = new FileInfo(path);
        var totalLength = fileInfo.Length;
        var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (!rangeStart.HasValue && !rangeEnd.HasValue)
            return Task.FromResult<BlobReadResult?>(new BlobReadResult(fs, totalLength, null, null, isPartial: false));

        var start = rangeStart ?? Math.Max(0, totalLength - (rangeEnd ?? 0));
        var end = rangeStart.HasValue ? Math.Min(rangeEnd ?? totalLength - 1, totalLength - 1) : totalLength - 1;

        if (start < 0 || start >= totalLength || end < start)
        {
            fs.Dispose();
            throw new ArgumentOutOfRangeException(nameof(rangeStart), "Requested byte range is not satisfiable.");
        }

        fs.Seek(start, SeekOrigin.Begin);
        var bounded = new BoundedReadStream(fs, end - start + 1);
        return Task.FromResult<BlobReadResult?>(new BlobReadResult(bounded, totalLength, start, end, isPartial: true,
            owner: fs));
    }

    public string? TryGetLocalFilePath(string storageKey)
    {
        var path = ResolveSafePath(storageKey);
        return File.Exists(path) ? path : null;
    }

    public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        var path = ResolveSafePath(storageKey);
        return Task.FromResult(File.Exists(path));
    }

    public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        var path = ResolveSafePath(storageKey);
        TryDeleteFile(path);
        return Task.CompletedTask;
    }

    public Task<string?> TryCreatePresignedDownloadUrlAsync(
        string storageKey,
        string downloadFileName,
        TimeSpan ttl,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<MultipartInitResult> InitiateMultipartUploadAsync(
        string tempKey,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        var uploadId = Guid.NewGuid().ToString("N");
        var uploadDir = ResolveUploadDirectory(uploadId);
        Directory.CreateDirectory(uploadDir);
        return Task.FromResult(new MultipartInitResult(uploadId, tempKey));
    }

    public async Task<MultipartPartResult> UploadPartAsync(
        string tempKey,
        string uploadId,
        int partNumber,
        Stream content,
        long? contentLength,
        CancellationToken cancellationToken = default)
    {
        if (partNumber is < 1 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(partNumber), "Part number must be between 1 and 10000.");

        var uploadDir = ResolveUploadDirectory(uploadId);
        if (!Directory.Exists(uploadDir))
            throw new InvalidOperationException($"Upload session '{uploadId}' does not exist.");

        var partFileName = string.Create(CultureInfo.InvariantCulture, $"part-{partNumber:D6}");
        var tempPartPath = Path.Combine(uploadDir, $"{partFileName}.{Guid.NewGuid():N}.tmp");
        var finalPartPath = Path.Combine(uploadDir, partFileName);

        using var partHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long written = 0;

        try
        {
            await using (var fs = new FileStream(
                             tempPartPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             CopyBufferSize,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    int read;
                    while ((read = await content.ReadAsync(buffer.AsMemory(0, CopyBufferSize), cancellationToken)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        partHash.AppendData(buffer, 0, read);
                        written += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await fs.FlushAsync(cancellationToken);
            }

            File.Move(tempPartPath, finalPartPath, overwrite: true);
            var etag = Convert.ToHexStringLower(partHash.GetHashAndReset());
            return new MultipartPartResult(partNumber, etag, written);
        }
        catch
        {
            TryDeleteFile(tempPartPath);
            throw;
        }
    }

    public async Task<StoredBlobResult> CompleteMultipartUploadAsync(
        string tempKey,
        string uploadId,
        IReadOnlyList<MultipartPartResult> parts,
        string fileName,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        if (parts.Count == 0)
            throw new InvalidOperationException("Cannot complete a multipart upload with zero parts.");

        var uploadDir = ResolveUploadDirectory(uploadId);
        if (!Directory.Exists(uploadDir))
            throw new InvalidOperationException($"Upload session '{uploadId}' does not exist.");

        var orderedPartNumbers = parts.Select(part => part.PartNumber).Order().ToArray();
        var tempDir = EnsureSubdirectory(".tmp");
        var assembledPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}.assembled");

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        long totalBytes = 0;

        try
        {
            await using (var outStream = new FileStream(
                             assembledPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             CopyBufferSize,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    foreach (var partNumber in orderedPartNumbers)
                    {
                        var partPath = Path.Combine(
                            uploadDir,
                            string.Create(CultureInfo.InvariantCulture, $"part-{partNumber:D6}"));
                        if (!File.Exists(partPath))
                            throw new FileNotFoundException($"Missing uploaded part {partNumber}.", partPath);

                        await using var partStream = new FileStream(
                            partPath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            CopyBufferSize,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);

                        int read;
                        while ((read = await partStream.ReadAsync(buffer.AsMemory(0, CopyBufferSize),
                                   cancellationToken)) > 0)
                        {
                            await outStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            sha256.AppendData(buffer, 0, read);
                            sha512.AppendData(buffer, 0, read);
                            totalBytes += read;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await outStream.FlushAsync(cancellationToken);
            }

            var sha256Hex = Convert.ToHexStringLower(sha256.GetHashAndReset());
            var sha512Hex = Convert.ToHexStringLower(sha512.GetHashAndReset());
            var storageKey = BlobStorageKey.ForSha256(sha256Hex);
            PromoteTempFileToCas(assembledPath, storageKey);
            TryDeleteDirectory(uploadDir);

            return new StoredBlobResult(sha256Hex, sha512Hex, totalBytes, storageKey, BlobStorageProvider.Local);
        }
        catch
        {
            TryDeleteFile(assembledPath);
            throw;
        }
    }

    public Task AbortMultipartUploadAsync(
        string tempKey,
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(uploadId))
            return Task.CompletedTask;

        var uploadDir = ResolveUploadDirectory(uploadId);
        TryDeleteDirectory(uploadDir);
        return Task.CompletedTask;
    }

    private void PromoteTempFileToCas(string tempPath, string storageKey)
    {
        var finalPath = ResolveSafePath(storageKey);
        var finalDir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(finalDir);

        if (File.Exists(finalPath))
        {
            TryDeleteFile(tempPath);
            return;
        }

        try
        {
            File.Move(tempPath, finalPath, overwrite: false);
        }
        catch (IOException) when (File.Exists(finalPath))
        {
            // Another concurrent writer stored the identical CAS blob first.
            TryDeleteFile(tempPath);
        }
    }

    private string EnsureSubdirectory(string relativeName)
    {
        var dir = Path.Combine(_rootPath, relativeName);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string ResolveUploadDirectory(string uploadId)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || uploadId.Any(c => !char.IsAsciiLetterOrDigit(c)))
            throw new ArgumentException("Invalid upload identifier.", nameof(uploadId));

        return ResolveSafePath($".uploads/{uploadId}");
    }

    private string ResolveSafePath(string storageKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);

        if (storageKey.Contains("..", StringComparison.Ordinal) ||
            storageKey.StartsWith('/') ||
            storageKey.StartsWith('\\'))
        {
            throw new ArgumentException("Invalid storage key.", nameof(storageKey));
        }

        var relative = storageKey.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(_rootPath, relative));

        if (!combined.StartsWith(_rootWithSeparator, StringComparison.Ordinal))
            throw new ArgumentException("Storage key escapes root directory.", nameof(storageKey));

        return combined;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup
        }
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _remaining;

        public BoundedReadStream(Stream inner, long length)
        {
            _inner = inner;
            _length = length;
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _length - _remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0)
                return 0;

            var toRead = (int)Math.Min(count, _remaining);
            var read = _inner.Read(buffer, offset, toRead);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
                return 0;

            var slice = buffer.Length > _remaining ? buffer[..(int)_remaining] : buffer;
            var read = await _inner.ReadAsync(slice, cancellationToken);
            _remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
