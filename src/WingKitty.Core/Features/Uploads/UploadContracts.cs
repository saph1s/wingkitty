using WingKitty.Core.Data.Entities;

namespace WingKitty.Core.Features.Uploads;

public sealed record InitUploadResult(
    Guid UploadId,
    Guid FeedId,
    string FileName,
    string ContentType,
    long ExpectedSizeBytes,
    long MaxChunkSizeBytes,
    DateTimeOffset ExpiresAt);

public sealed record UploadSessionStatusResult(
    Guid UploadId,
    Guid FeedId,
    string FileName,
    string ContentType,
    long ExpectedSizeBytes,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<UploadPartRecord> UploadedParts);

public sealed record CompleteUploadResult(
    string Sha256,
    string Sha512,
    long SizeBytes,
    string FileName,
    string ContentType,
    bool Deduplicated);
