using System.Collections.Frozen;

namespace WingKitty.Core.Features.Notifications;

public static class NotificationEventTypes
{
    public const string PackagePublished = "package.published";
    public const string PackagePendingApproval = "package.pending_approval";
    public const string PackageApproved = "package.approved";
    public const string PackageRejected = "package.rejected";
    public const string PackagePromoted = "package.promoted";
    public const string PackageQuarantined = "package.quarantined";
    public const string PackageDeleted = "package.deleted";
    public const string FeedTokenRotated = "feed.token_rotated";
    public const string PackageLinkBroken = "package.link_broken";
    public const string PackageHashDrift = "package.hash_drift";
    public const string NotificationTest = "notification.test";

    public static IReadOnlyList<string> All { get; } =
    [
        PackagePublished,
        PackagePendingApproval,
        PackageApproved,
        PackageRejected,
        PackagePromoted,
        PackageQuarantined,
        PackageDeleted,
        FeedTokenRotated,
        PackageLinkBroken,
        PackageHashDrift,
    ];

    public static FrozenSet<string> ValidSet { get; } =
        All.Append("*").ToFrozenSet(StringComparer.Ordinal);
}

public sealed record NotificationConfigFieldDescriptor(
    string Name,
    string Label,
    string Type,
    bool Required,
    bool IsSecret,
    string? Placeholder = null);

public sealed record NotificationProviderDescriptor(
    string ProviderKey,
    string DisplayName,
    string Description,
    IReadOnlyList<NotificationConfigFieldDescriptor> Fields);

public sealed record NotificationRuleDto(
    Guid Id,
    string Name,
    string Provider,
    Dictionary<string, string> Config,
    string[] SubscribedEvents,
    Guid? FeedId,
    string? FeedSlug,
    bool Enabled,
    DateTimeOffset CreatedAt);

public sealed record SaveNotificationRuleCommand(
    string Name,
    string Provider,
    Dictionary<string, string> Config,
    string[] SubscribedEvents,
    Guid? FeedId,
    bool Enabled);

public sealed record NotificationDeliveryDto(
    Guid Id,
    Guid WebhookId,
    string EventType,
    string PayloadJson,
    int? HttpStatusCode,
    bool Succeeded,
    string? ErrorMessage,
    DateTimeOffset AttemptedAt);
