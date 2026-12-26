using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Options;
using WingKitty.Core.Storage;

namespace WingKitty.Core.Features.Uploads;

public sealed partial class UploadService(
    AppDbContext db,
    IBlobStore blobStore,
    BlobRegistryService blobRegistry,
    IOptions<WingKittyOptions> options,
    TimeProvider timeProvider,
    ILogger<UploadService> logger)
{
    public async Task<InitUploadResult> InitUploadAsync(
        Guid feedId,
        Guid? initiatedByUserId,
        string fileName,
        string? contentType,
        long expectedSizeBytes,
        CancellationToken cancellationToken = default)
    {
        if (expectedSizeBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedSizeBytes), "Expected file size cannot be negative.");

        var feedExists = await db.Feeds.AnyAsync(f => f.Id == feedId, cancellationToken);
        if (!feedExists)
            throw new KeyNotFoundException($"Feed '{feedId}' was not found.");

        var safeFileName = BlobStorageKey.SanitizeFileName(fileName);
        var safeContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim();
        var sessionId = Guid.CreateVersion7();
        var tempKey = BlobStorageKey.ForTempUpload(sessionId);

        var init = await blobStore.InitiateMultipartUploadAsync(tempKey, safeContentType, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var ttlHours = Math.Clamp(options.Value.Storage.UploadSessionTtlHours, 1, 168);

        var session = new UploadSession
        {
            Id = sessionId,
            FeedId = feedId,
            InitiatedByUserId = initiatedByUserId,
            FileName = safeFileName,
            ContentType = safeContentType,
            ExpectedSizeBytes = expectedSizeBytes,
            StorageProvider = blobStore.Provider,
            ProviderUploadId = init.UploadId,
            TempStorageKey = init.TempStorageKey,
            Parts = [],
            CreatedAt = now,
            ExpiresAt = now.AddHours(ttlHours),
        };

        db.UploadSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);

        return new InitUploadResult(
            session.Id,
            session.FeedId,
            session.FileName,
            session.ContentType,
            session.ExpectedSizeBytes,
            options.Value.Storage.MaxChunkSizeBytes,
            session.ExpiresAt);
    }

    public async Task<UploadSession?> FindSessionAsync(Guid uploadId, CancellationToken cancellationToken = default) =>
        await db.UploadSessions.FirstOrDefaultAsync(s => s.Id == uploadId, cancellationToken);

    public async Task<UploadSessionStatusResult?> GetStatusAsync(
        Guid uploadId,
        CancellationToken cancellationToken = default)
    {
        var session = await db.UploadSessions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == uploadId, cancellationToken);

        if (session is null)
            return null;

        var parts = (session.Parts ?? [])
            .OrderBy(p => p.PartNumber)
            .ToArray();

        return new UploadSessionStatusResult(
            session.Id,
            session.FeedId,
            session.FileName,
            session.ContentType,
            session.ExpectedSizeBytes,
            session.ExpiresAt,
            parts);
    }

    public async Task<MultipartPartResult> UploadPartAsync(
        Guid uploadId,
        int partNumber,
        Stream content,
        long? contentLength,
        CancellationToken cancellationToken = default)
    {
        if (partNumber is < 1 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(partNumber), "Part number must be between 1 and 10000.");

        var session = await db.UploadSessions
                          .AsNoTracking()
                          .FirstOrDefaultAsync(s => s.Id == uploadId, cancellationToken)
                      ?? throw new KeyNotFoundException($"Upload session '{uploadId}' was not found.");

        if (session.ExpiresAt <= timeProvider.GetUtcNow())
            throw new InvalidOperationException("Upload session has expired.");

        if (string.IsNullOrWhiteSpace(session.TempStorageKey) || string.IsNullOrWhiteSpace(session.ProviderUploadId))
            throw new InvalidOperationException("Upload session is missing storage provider metadata.");

        var maxChunk = Math.Max(1024L * 1024L, options.Value.Storage.MaxChunkSizeBytes);
        await using var boundedStream = new BoundedInputStream(content, maxChunk);

        var result = await blobStore.UploadPartAsync(
            session.TempStorageKey,
            session.ProviderUploadId,
            partNumber,
            boundedStream,
            contentLength,
            cancellationToken);

        // Lock the session row on PostgreSQL so parallel part uploads never overwrite each other's Parts JSON.
        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (useTransaction)
        {
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM upload_sessions WHERE \"Id\" = {uploadId} FOR UPDATE",
                cancellationToken);
        }

        var lockedSession = await db.UploadSessions.FirstOrDefaultAsync(s => s.Id == uploadId, cancellationToken)
                            ?? throw new KeyNotFoundException($"Upload session '{uploadId}' was not found.");

        if (lockedSession.ExpiresAt <= timeProvider.GetUtcNow())
            throw new InvalidOperationException("Upload session has expired.");

        var updatedParts = (lockedSession.Parts ?? [])
            .Where(p => p.PartNumber != partNumber)
            .Append(new UploadPartRecord
            {
                PartNumber = result.PartNumber,
                ETag = result.ETag,
                SizeBytes = result.SizeBytes,
            })
            .OrderBy(p => p.PartNumber)
            .ToList();

        lockedSession.Parts = updatedParts;
        await db.SaveChangesAsync(cancellationToken);

        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        return result;
    }

    public async Task<CompleteUploadResult> CompleteUploadAsync(
        Guid uploadId,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedExpected = string.IsNullOrWhiteSpace(expectedSha256)
            ? null
            : BlobStorageKey.NormalizeSha256(expectedSha256);

        var session = await db.UploadSessions.FirstOrDefaultAsync(s => s.Id == uploadId, cancellationToken)
                      ?? throw new KeyNotFoundException($"Upload session '{uploadId}' was not found.");

        if (session.ExpiresAt <= timeProvider.GetUtcNow())
            throw new InvalidOperationException("Upload session has expired.");

        if (string.IsNullOrWhiteSpace(session.TempStorageKey) || string.IsNullOrWhiteSpace(session.ProviderUploadId))
            throw new InvalidOperationException("Upload session is missing storage provider metadata.");

        var parts = (session.Parts ?? [])
            .OrderBy(p => p.PartNumber)
            .Select(p => new MultipartPartResult(p.PartNumber, p.ETag, p.SizeBytes))
            .ToArray();

        if (parts.Length == 0)
            throw new InvalidOperationException("No parts have been uploaded for this session.");

        var stored = await blobStore.CompleteMultipartUploadAsync(
            session.TempStorageKey,
            session.ProviderUploadId,
            parts,
            session.FileName,
            session.ContentType,
            cancellationToken);

        if (normalizedExpected is not null &&
            !string.Equals(stored.Sha256, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            // Clean up untracked CAS file and consumed session row so no orphaned storage remains.
            var alreadyTracked = await db.Blobs.AsNoTracking()
                .AnyAsync(b => b.Sha256 == stored.Sha256, CancellationToken.None);
            if (!alreadyTracked)
                await blobStore.DeleteAsync(stored.StorageKey, CancellationToken.None);

            db.UploadSessions.Remove(session);
            await db.SaveChangesAsync(CancellationToken.None);

            throw new InvalidOperationException(
                $"Uploaded file SHA-256 '{stored.Sha256}' does not match expected '{normalizedExpected}'.");
        }

        var registered = await blobRegistry.RegisterOrDeduplicateAsync(
            stored,
            session.FileName,
            session.ContentType,
            incrementRefCount: false,
            cancellationToken);

        db.UploadSessions.Remove(session);
        await db.SaveChangesAsync(cancellationToken);

        return new CompleteUploadResult(
            registered.Blob.Sha256,
            registered.Blob.Sha512,
            registered.Blob.SizeBytes,
            registered.Blob.OriginalFileName,
            registered.Blob.ContentType,
            registered.Deduplicated);
    }

    public async Task<bool> AbortUploadAsync(Guid uploadId, CancellationToken cancellationToken = default)
    {
        var session = await db.UploadSessions.FirstOrDefaultAsync(s => s.Id == uploadId, cancellationToken);
        if (session is null)
            return false;

        if (!string.IsNullOrWhiteSpace(session.TempStorageKey) && !string.IsNullOrWhiteSpace(session.ProviderUploadId))
        {
            await blobStore.AbortMultipartUploadAsync(
                session.TempStorageKey,
                session.ProviderUploadId,
                cancellationToken);
        }

        db.UploadSessions.Remove(session);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<int> CleanupExpiredSessionsAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var expired = await db.UploadSessions
            .Where(s => s.ExpiresAt <= now)
            .OrderBy(s => s.ExpiresAt)
            .Take(200)
            .ToListAsync(cancellationToken);

        if (expired.Count == 0)
            return 0;

        var removed = new List<UploadSession>(expired.Count);
        foreach (var session in expired)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(session.TempStorageKey) &&
                    !string.IsNullOrWhiteSpace(session.ProviderUploadId))
                {
                    await blobStore.AbortMultipartUploadAsync(
                        session.TempStorageKey,
                        session.ProviderUploadId,
                        cancellationToken);
                }

                removed.Add(session);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogAbortExpiredUploadFailed(logger, ex, session.Id);
            }
        }

        if (removed.Count == 0)
            return 0;

        db.UploadSessions.RemoveRange(removed);
        await db.SaveChangesAsync(cancellationToken);
        return removed.Count;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Failed to abort expired upload session {UploadId} in blob storage")]
    private static partial void LogAbortExpiredUploadFailed(ILogger logger, Exception exception, Guid uploadId);
}
