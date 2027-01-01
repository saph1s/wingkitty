using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Features.LinkHealth;

public sealed record LinkHealthCheckItemResultDto(
    Guid InstallerId,
    string PackageIdentifier,
    string Version,
    string ExternalUrl,
    LinkHealthStatus PreviousStatus,
    LinkHealthStatus CurrentStatus,
    bool HashVerified,
    bool AutoQuarantined,
    string? Detail);

public sealed record LinkHealthCheckSummaryDto(
    int CheckedCount,
    int HealthyCount,
    int BrokenCount,
    int HashDriftCount,
    int AutoQuarantinedCount,
    IReadOnlyList<LinkHealthCheckItemResultDto> Items);

public sealed record LinkHealthFeedSummaryDto(
    string FeedSlug,
    int ExternalInstallerCount,
    int HealthyCount,
    int BrokenCount,
    int HashDriftCount,
    int UnknownCount,
    DateTimeOffset? LastCheckedAt);

public sealed record LinkProbeOutcome(
    LinkHealthStatus Status,
    bool HashVerified,
    string? ObservedSha256,
    int? HttpStatusCode,
    string? Detail);
