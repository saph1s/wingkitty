using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;

namespace WingKitty.Core.Storage;

public sealed record RegisteredBlobResult(
    Blob Blob,
    bool Deduplicated);

public sealed class BlobRegistryService(AppDbContext db, TimeProvider timeProvider)
{
    public async Task<RegisteredBlobResult> RegisterOrDeduplicateAsync(
        StoredBlobResult stored,
        string originalFileName,
        string contentType,
        bool incrementRefCount = false,
        CancellationToken cancellationToken = default)
    {
        var safeFileName = BlobStorageKey.SanitizeFileName(originalFileName);
        var safeContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim();

        var existing = await db.Blobs.FirstOrDefaultAsync(b => b.Sha256 == stored.Sha256, cancellationToken);
        if (existing is not null)
        {
            if (incrementRefCount)
            {
                existing.RefCount++;
                await db.SaveChangesAsync(cancellationToken);
            }

            return new RegisteredBlobResult(existing, Deduplicated: true);
        }

        var blob = new Blob
        {
            Sha256 = stored.Sha256,
            Sha512 = stored.Sha512,
            StorageProvider = stored.Provider,
            StorageKey = stored.StorageKey,
            SizeBytes = stored.SizeBytes,
            OriginalFileName = safeFileName,
            ContentType = safeContentType,
            RefCount = incrementRefCount ? 1 : 0,
            CreatedAt = timeProvider.GetUtcNow(),
        };

        db.Blobs.Add(blob);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return new RegisteredBlobResult(blob, Deduplicated: false);
        }
        catch (DbUpdateException)
        {
            // Concurrent upload inserted the same SHA-256 first.
            db.Entry(blob).State = EntityState.Detached;
            var raced = await db.Blobs.FirstAsync(b => b.Sha256 == stored.Sha256, cancellationToken);
            if (incrementRefCount)
            {
                raced.RefCount++;
                await db.SaveChangesAsync(cancellationToken);
            }

            return new RegisteredBlobResult(raced, Deduplicated: true);
        }
    }

    public async Task IncrementRefCountAsync(string sha256, CancellationToken cancellationToken = default)
    {
        var normalized = BlobStorageKey.NormalizeSha256(sha256);
        await db.Blobs
            .Where(b => b.Sha256 == normalized)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.RefCount, b => b.RefCount + 1), cancellationToken);
    }

    public async Task DecrementRefCountAsync(string sha256, CancellationToken cancellationToken = default)
    {
        var normalized = BlobStorageKey.NormalizeSha256(sha256);
        await db.Blobs
            .Where(b => b.Sha256 == normalized && b.RefCount > 0)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.RefCount, b => b.RefCount - 1), cancellationToken);
    }

    public async Task IncrementRefCountsAsync(
        IEnumerable<string> hashes,
        CancellationToken cancellationToken = default)
    {
        foreach (var group in hashes
                     .Where(h => !string.IsNullOrWhiteSpace(h))
                     .Select(BlobStorageKey.NormalizeSha256)
                     .GroupBy(h => h, StringComparer.Ordinal))
        {
            var sha = group.Key;
            var delta = group.Count();
            await db.Blobs
                .Where(b => b.Sha256 == sha)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.RefCount, b => b.RefCount + delta), cancellationToken);
        }
    }

    public async Task DecrementRefCountsAsync(
        IEnumerable<string> hashes,
        CancellationToken cancellationToken = default)
    {
        foreach (var group in hashes
                     .Where(h => !string.IsNullOrWhiteSpace(h))
                     .Select(BlobStorageKey.NormalizeSha256)
                     .GroupBy(h => h, StringComparer.Ordinal))
        {
            var sha = group.Key;
            var delta = group.Count();
            await db.Blobs
                .Where(b => b.Sha256 == sha && b.RefCount > 0)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(b => b.RefCount, b => b.RefCount > delta ? b.RefCount - delta : 0),
                    cancellationToken);
        }
    }
}
