namespace WingKitty.Core.Storage;

public sealed record StoredBlobResult(
    string Sha256,
    string Sha512,
    long SizeBytes,
    string StorageKey);

public interface IBlobStore
{
    Task<StoredBlobResult> PutAsync(
        Stream content,
        string fileName,
        string contentType,
        CancellationToken cancellationToken = default);

    Task<Stream?> OpenReadAsync(
        string storageKey,
        CancellationToken cancellationToken = default);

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
}
