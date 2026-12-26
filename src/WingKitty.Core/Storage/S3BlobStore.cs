using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Options;

namespace WingKitty.Core.Storage;

/// <summary>
/// S3-compatible Content-Addressable blob store targeting SeaweedFS, AWS S3, and Ceph RGW.
/// Supports native S3 Multipart uploads, streaming SHA-256 + SHA-512 verification, CAS dedup,
/// byte-range reads, and optional split internal/public endpoints for Pre-signed URLs.
/// </summary>
public sealed partial class S3BlobStore : IBlobStore, IDisposable
{
    private const int CopyBufferSize = 81_920;
    private const long SinglePutThresholdBytes = 64L * 1024 * 1024;
    private const long MultipartCopyThresholdBytes = 4L * 1024 * 1024 * 1024;
    private const long MultipartChunkBytes = 64L * 1024 * 1024;

    private readonly IAmazonS3 _client;
    private readonly IAmazonS3 _presignClient;
    private readonly bool _ownsClients;
    private readonly string _bucket;
    private readonly ILogger<S3BlobStore> _logger;
    private readonly SemaphoreSlim _bucketLock = new(1, 1);
    private volatile bool _bucketVerified;

    public S3BlobStore(IOptions<WingKittyOptions> options, ILogger<S3BlobStore> logger)
    {
        var s3 = options.Value.Storage.S3;
        _bucket = string.IsNullOrWhiteSpace(s3.Bucket) ? "wingkitty" : s3.Bucket.Trim();
        _logger = logger;
        _client = CreateClient(s3, s3.Endpoint);
        _presignClient = !string.IsNullOrWhiteSpace(s3.PublicEndpoint) &&
                         !string.Equals(s3.PublicEndpoint, s3.Endpoint, StringComparison.OrdinalIgnoreCase)
            ? CreateClient(s3, s3.PublicEndpoint)
            : _client;
        _ownsClients = true;
    }

    internal S3BlobStore(IAmazonS3 client, string bucket, ILogger<S3BlobStore> logger, IAmazonS3? presignClient = null)
    {
        _client = client;
        _presignClient = presignClient ?? client;
        _bucket = bucket;
        _logger = logger;
        _ownsClients = false;
    }

    public BlobStorageProvider Provider => BlobStorageProvider.S3;

    public async Task<StoredBlobResult> PutAsync(
        Stream content,
        string fileName,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await EnsureBucketExistsAsync(cancellationToken);

        var tempFile = Path.Combine(Path.GetTempPath(), $"wk-s3-{Guid.NewGuid():N}.tmp");
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        long totalBytes = 0;

        try
        {
            await using (var fs = new FileStream(
                             tempFile,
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

            if (!await ExistsAsync(storageKey, cancellationToken))
                await UploadLocalFileAsync(tempFile, storageKey, contentType, totalBytes, cancellationToken);

            return new StoredBlobResult(sha256Hex, sha512Hex, totalBytes, storageKey, BlobStorageProvider.S3);
        }
        finally
        {
            TryDeleteTempFile(tempFile);
        }
    }

    public async Task<Stream?> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _bucket,
                Key = storageKey,
            }, cancellationToken);

            return new OwnedS3Stream(response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<BlobReadResult?> OpenReadRangeAsync(
        string storageKey,
        long? rangeStart,
        long? rangeEnd,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var head = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = _bucket,
                Key = storageKey,
            }, cancellationToken);

            var totalLength = head.ContentLength;
            var request = new GetObjectRequest
            {
                BucketName = _bucket,
                Key = storageKey,
            };

            long? resolvedStart = null;
            long? resolvedEnd = null;
            var isPartial = rangeStart.HasValue || rangeEnd.HasValue;

            if (isPartial)
            {
                var start = rangeStart ?? Math.Max(0, totalLength - (rangeEnd ?? 0));
                var end = rangeStart.HasValue
                    ? Math.Min(rangeEnd ?? totalLength - 1, totalLength - 1)
                    : totalLength - 1;
                if (start < 0 || start >= totalLength || end < start)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(rangeStart),
                        "Requested byte range is not satisfiable.");
                }

                resolvedStart = start;
                resolvedEnd = end;
                request.ByteRange = new ByteRange(start, end);
            }

            var response = await _client.GetObjectAsync(request, cancellationToken);
            return new BlobReadResult(
                response.ResponseStream,
                totalLength,
                resolvedStart,
                resolvedEnd,
                isPartial,
                owner: response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public string? TryGetLocalFilePath(string storageKey) => null;

    public async Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = _bucket,
                Key = storageKey,
            }, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = _bucket,
                Key = storageKey,
            }, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already deleted
        }
    }

    public async Task<string?> TryCreatePresignedDownloadUrlAsync(
        string storageKey,
        string downloadFileName,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        var safeName = BlobStorageKey.SanitizeFileName(downloadFileName);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = _bucket,
            Key = storageKey,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(ttl),
            ResponseHeaderOverrides = new ResponseHeaderOverrides
            {
                ContentDisposition =
                    $"attachment; filename=\"{safeName}\"; filename*=UTF-8''{Uri.EscapeDataString(safeName)}",
            },
        };

        return await _presignClient.GetPreSignedURLAsync(request);
    }

    public async Task<MultipartInitResult> InitiateMultipartUploadAsync(
        string tempKey,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        await EnsureBucketExistsAsync(cancellationToken);

        var response = await _client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = _bucket,
            Key = tempKey,
            ContentType = contentType,
        }, cancellationToken);

        return new MultipartInitResult(response.UploadId, tempKey);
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

        // Buffer non-seekable streams (e.g. ASP.NET Core Request.Body) to a temp file so SigV4 payload sizing works reliably.
        string? tempFile = null;
        Stream uploadStream = content;
        long size;

        try
        {
            if (content.CanSeek)
            {
                size = content.Length - content.Position;
            }
            else
            {
                tempFile = Path.Combine(Path.GetTempPath(), $"wk-part-{Guid.NewGuid():N}.tmp");
                await using (var fs = new FileStream(
                                 tempFile,
                                 FileMode.CreateNew,
                                 FileAccess.Write,
                                 FileShare.None,
                                 CopyBufferSize,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await content.CopyToAsync(fs, CopyBufferSize, cancellationToken);
                    await fs.FlushAsync(cancellationToken);
                    size = fs.Length;
                }

                uploadStream = new FileStream(
                    tempFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    CopyBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            }

            var response = await _client.UploadPartAsync(new UploadPartRequest
            {
                BucketName = _bucket,
                Key = tempKey,
                UploadId = uploadId,
                PartNumber = partNumber,
                InputStream = uploadStream,
                PartSize = size,
            }, cancellationToken);

            return new MultipartPartResult(partNumber, response.ETag.Trim('"'), size);
        }
        finally
        {
            if (tempFile is not null)
            {
                await uploadStream.DisposeAsync();
                TryDeleteTempFile(tempFile);
            }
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

        var ordered = parts
            .OrderBy(p => p.PartNumber)
            .Select(p => new PartETag(p.PartNumber, p.ETag))
            .ToList();

        await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
        {
            BucketName = _bucket,
            Key = tempKey,
            UploadId = uploadId,
            PartETags = ordered,
        }, cancellationToken);

        try
        {
            // Stream the completed object once to compute authoritative SHA-256 and SHA-512 server-side.
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            long totalBytes = 0;

            using (var getResponse = await _client.GetObjectAsync(new GetObjectRequest
                   {
                       BucketName = _bucket,
                       Key = tempKey,
                   }, cancellationToken))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    int read;
                    while ((read = await getResponse.ResponseStream.ReadAsync(buffer.AsMemory(0, CopyBufferSize),
                               cancellationToken)) > 0)
                    {
                        sha256.AppendData(buffer, 0, read);
                        sha512.AppendData(buffer, 0, read);
                        totalBytes += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            var sha256Hex = Convert.ToHexStringLower(sha256.GetHashAndReset());
            var sha512Hex = Convert.ToHexStringLower(sha512.GetHashAndReset());
            var storageKey = BlobStorageKey.ForSha256(sha256Hex);

            if (!await ExistsAsync(storageKey, cancellationToken))
                await CopyObjectToCasAsync(tempKey, storageKey, totalBytes, contentType, cancellationToken);

            return new StoredBlobResult(sha256Hex, sha512Hex, totalBytes, storageKey, BlobStorageProvider.S3);
        }
        finally
        {
            await DeleteAsync(tempKey, CancellationToken.None);
        }
    }

    public async Task AbortMultipartUploadAsync(
        string tempKey,
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(uploadId))
            return;

        try
        {
            await _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
            {
                BucketName = _bucket,
                Key = tempKey,
                UploadId = uploadId,
            }, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Already aborted or expired
        }
    }

    public void Dispose()
    {
        _bucketLock.Dispose();
        if (!_ownsClients)
            return;

        if (!ReferenceEquals(_presignClient, _client))
            _presignClient.Dispose();

        _client.Dispose();
    }

    private async Task EnsureBucketExistsAsync(CancellationToken cancellationToken)
    {
        if (_bucketVerified)
            return;

        await _bucketLock.WaitAsync(cancellationToken);
        try
        {
            if (_bucketVerified)
                return;

            try
            {
                await _client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = _bucket,
                    MaxKeys = 1,
                }, cancellationToken);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                LogCreatingBucket(_logger, _bucket);
                await _client.PutBucketAsync(new PutBucketRequest { BucketName = _bucket }, cancellationToken);
            }

            _bucketVerified = true;
        }
        finally
        {
            _bucketLock.Release();
        }
    }

    private async Task UploadLocalFileAsync(
        string filePath,
        string storageKey,
        string contentType,
        long totalBytes,
        CancellationToken cancellationToken)
    {
        if (totalBytes <= SinglePutThresholdBytes)
        {
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                CopyBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await _client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = _bucket,
                Key = storageKey,
                InputStream = fs,
                ContentType = contentType,
                AutoCloseStream = false,
            }, cancellationToken);
            return;
        }

        var init = await _client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = _bucket,
            Key = storageKey,
            ContentType = contentType,
        }, cancellationToken);

        var etags = new List<PartETag>();
        try
        {
            long offset = 0;
            var partNumber = 1;
            while (offset < totalBytes)
            {
                var partSize = Math.Min(MultipartChunkBytes, totalBytes - offset);
                var resp = await _client.UploadPartAsync(new UploadPartRequest
                {
                    BucketName = _bucket,
                    Key = storageKey,
                    UploadId = init.UploadId,
                    PartNumber = partNumber++,
                    FilePath = filePath,
                    FilePosition = offset,
                    PartSize = partSize,
                }, cancellationToken);

                etags.Add(new PartETag(resp.PartNumber ?? partNumber - 1, resp.ETag));
                offset += partSize;
            }

            await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = _bucket,
                Key = storageKey,
                UploadId = init.UploadId,
                PartETags = etags,
            }, cancellationToken);
        }
        catch
        {
            await AbortMultipartUploadAsync(storageKey, init.UploadId, CancellationToken.None);
            throw;
        }
    }

    private async Task CopyObjectToCasAsync(
        string sourceKey,
        string destinationKey,
        long totalBytes,
        string contentType,
        CancellationToken cancellationToken)
    {
        if (totalBytes <= MultipartCopyThresholdBytes)
        {
            await _client.CopyObjectAsync(new CopyObjectRequest
            {
                SourceBucket = _bucket,
                SourceKey = sourceKey,
                DestinationBucket = _bucket,
                DestinationKey = destinationKey,
                MetadataDirective = S3MetadataDirective.REPLACE,
                ContentType = contentType,
            }, cancellationToken);
            return;
        }

        var init = await _client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest
        {
            BucketName = _bucket,
            Key = destinationKey,
            ContentType = contentType,
        }, cancellationToken);

        var etags = new List<PartETag>();
        try
        {
            long offset = 0;
            var partNumber = 1;
            while (offset < totalBytes)
            {
                var end = Math.Min(offset + MultipartChunkBytes - 1, totalBytes - 1);
                var copyPart = await _client.CopyPartAsync(new CopyPartRequest
                {
                    SourceBucket = _bucket,
                    SourceKey = sourceKey,
                    DestinationBucket = _bucket,
                    DestinationKey = destinationKey,
                    UploadId = init.UploadId,
                    PartNumber = partNumber++,
                    FirstByte = offset,
                    LastByte = end,
                }, cancellationToken);

                etags.Add(new PartETag(copyPart.PartNumber ?? partNumber - 1, copyPart.ETag));
                offset = end + 1;
            }

            await _client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = _bucket,
                Key = destinationKey,
                UploadId = init.UploadId,
                PartETags = etags,
            }, cancellationToken);
        }
        catch
        {
            await AbortMultipartUploadAsync(destinationKey, init.UploadId, CancellationToken.None);
            throw;
        }
    }

    private static AmazonS3Client CreateClient(S3StorageOptions s3, string? endpoint)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = s3.ForcePathStyle,
        };

        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            config.ServiceURL = endpoint;
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(s3.Region) ? "us-east-1" : s3.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(
                string.IsNullOrWhiteSpace(s3.Region) ? "us-east-1" : s3.Region);
        }

        if (!string.IsNullOrWhiteSpace(s3.AccessKey) && !string.IsNullOrWhiteSpace(s3.SecretKey))
        {
            var creds = new BasicAWSCredentials(s3.AccessKey, s3.SecretKey);
            return new AmazonS3Client(creds, config);
        }

        return new AmazonS3Client(config);
    }

    private static void TryDeleteTempFile(string path)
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Creating S3 bucket '{Bucket}' on first use")]
    private static partial void LogCreatingBucket(ILogger logger, string bucket);

    private sealed class OwnedS3Stream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => response.ContentLength;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                response.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync();
            response.Dispose();
            await base.DisposeAsync();
        }
    }
}
