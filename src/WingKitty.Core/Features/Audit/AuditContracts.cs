namespace WingKitty.Core.Features.Audit;

public sealed record AuditRecordRequest(
    Guid? ActorUserId,
    string? ActorName,
    string Action,
    string ResourceType,
    string ResourceId,
    object? Details = null,
    string? SourceIp = null);

public sealed record AuditEventDto(
    Guid Id,
    DateTimeOffset Timestamp,
    Guid? ActorUserId,
    string? ActorName,
    string Action,
    string ResourceType,
    string ResourceId,
    string? DetailsJson,
    string? SourceIp,
    string? PreviousHashSha512,
    string? EntryHashSha512);

public sealed record AuditEventPageDto(
    IReadOnlyList<AuditEventDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record AuditEventQuery(
    string? Action = null,
    string? ResourceType = null,
    string? Actor = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Page = 1,
    int PageSize = 50);

public sealed record AuditCheckpointDto(
    Guid Id,
    Guid? FromEventId,
    Guid ToEventId,
    int EventCount,
    string HeadHashSha512,
    string SigningKeyId,
    string Algorithm,
    string SignatureBase64,
    DateTimeOffset CreatedAt);

public sealed record AuditChainVerificationResult(
    bool IsValid,
    int CheckedEvents,
    int CheckedCheckpoints,
    string? HeadHashSha512,
    IReadOnlyList<Guid> BrokenEventIds,
    IReadOnlyList<Guid> InvalidCheckpointIds,
    DateTimeOffset VerifiedAt);
