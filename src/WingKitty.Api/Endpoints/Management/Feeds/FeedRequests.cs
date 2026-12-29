using System.ComponentModel.DataAnnotations;
using WingKitty.Core.Data.Enums;

namespace WingKitty.Api.Endpoints.Management.Feeds;

public sealed record CreateFeedRequest(
    [property: Required, StringLength(64, MinimumLength = 2)]
    string Slug,
    [property: Required, StringLength(128, MinimumLength = 2)]
    string DisplayName,
    [property: StringLength(1024)] string? Description,
    FeedType FeedType = FeedType.Hosted,
    FeedAuthMode AuthMode = FeedAuthMode.UrlToken,
    DeliveryMode DeliveryMode = DeliveryMode.Inherit,
    bool AllowAnonymousCatalog = false,
    bool RequireAuthenticode = false,
    bool RequireFourEyesApproval = false,
    [property: MaxLength(128)] string[]? AllowedCidrs = null,
    bool IsImmutable = false,
    [property: MaxLength(128)] string[]? AllowedAuthenticodeThumbprints = null);

public sealed record UpdateFeedRequest(
    [property: Required, StringLength(128, MinimumLength = 2)]
    string DisplayName,
    [property: StringLength(1024)] string? Description,
    FeedAuthMode AuthMode = FeedAuthMode.UrlToken,
    DeliveryMode DeliveryMode = DeliveryMode.Inherit,
    bool AllowAnonymousCatalog = false,
    bool RequireAuthenticode = false,
    bool RequireFourEyesApproval = false,
    [property: MaxLength(128)] string[]? AllowedCidrs = null,
    bool IsImmutable = false,
    [property: MaxLength(128)] string[]? AllowedAuthenticodeThumbprints = null);

public sealed record CreateFeedTokenRequest(
    [property: Required, StringLength(128, MinimumLength = 2)]
    string Name,
    [property: MaxLength(10)] string[]? Scopes = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record RotateFeedTokenRequest(
    [property: Range(0, 2160)] int GraceHours = 72);

public sealed record OnboardingExportRequest(
    string? RawToken = null,
    bool ExplicitSource = false);
