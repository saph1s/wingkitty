using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Features.Feeds;

public sealed record FeedSummaryDto(
    Guid Id,
    string Slug,
    string DisplayName,
    string? Description,
    FeedType FeedType,
    FeedAuthMode AuthMode,
    DeliveryMode DeliveryMode,
    bool AllowAnonymousCatalog,
    bool RequireAuthenticode,
    bool RequireFourEyesApproval,
    string[] AllowedCidrs,
    int PackageCount,
    int PublishedVersionCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool IsImmutable = false,
    string[]? AllowedAuthenticodeThumbprints = null);

public sealed record CreateFeedCommand(
    string Slug,
    string DisplayName,
    string? Description,
    FeedType FeedType,
    FeedAuthMode AuthMode,
    DeliveryMode DeliveryMode,
    bool AllowAnonymousCatalog,
    bool RequireAuthenticode,
    bool RequireFourEyesApproval,
    string[]? AllowedCidrs,
    bool IsImmutable = false,
    string[]? AllowedAuthenticodeThumbprints = null);

public sealed record UpdateFeedCommand(
    string DisplayName,
    string? Description,
    FeedAuthMode AuthMode,
    DeliveryMode DeliveryMode,
    bool AllowAnonymousCatalog,
    bool RequireAuthenticode,
    bool RequireFourEyesApproval,
    string[]? AllowedCidrs,
    bool IsImmutable = false,
    string[]? AllowedAuthenticodeThumbprints = null);

public sealed record FeedTokenDto(
    Guid Id,
    Guid FeedId,
    string Name,
    string Prefix,
    string[] Scopes,
    DateTimeOffset? GraceUntil,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset CreatedAt,
    bool IsExpired);

public sealed record IssuedFeedTokenResult(
    FeedTokenDto Token,
    string RawToken);

public sealed record RotatedFeedTokenResult(
    FeedTokenDto NewToken,
    string RawToken,
    FeedTokenDto PreviousToken);

public sealed record GpoOnboardingResult(
    string SourceName,
    string SourceIdentifier,
    string SourceUrl,
    string AuthMode,
    string AdmxAdditionalSourcesJson,
    string RegistryFileContent,
    string PowerShellScript,
    string IntuneOmaUriPath,
    string IntuneOmaUriValue);
