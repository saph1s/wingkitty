using System.Collections.Frozen;

namespace WingKitty.Core.Security;

/// <summary>
/// Canonical catalog of atomic permission keys used across WingKitty.
/// Handlers MUST authorize against these atomic keys rather than hardcoded role names.
/// </summary>
public static class Permissions
{
    // System-scoped permissions
    public const string SystemSettingsManage = "system.settings.manage";
    public const string SystemUsersManage = "system.users.manage";
    public const string SystemGroupsManage = "system.groups.manage";
    public const string SystemRolesManage = "system.roles.manage";
    public const string SystemFeedsCreate = "system.feeds.create";
    public const string SystemAuditRead = "system.audit.read";
    public const string SystemWebhooksManage = "system.webhooks.manage";
    public const string SystemStorageManage = "system.storage.manage";
    public const string SystemProfilesManage = "system.profiles.manage";

    // Feed- and package-scoped permissions
    public const string FeedRead = "feed.read";
    public const string FeedManage = "feed.manage";
    public const string FeedTokensManage = "feed.tokens.manage";
    public const string PackageUpload = "package.upload";
    public const string PackagePublish = "package.publish";
    public const string PackageApprove = "package.approve";
    public const string PackagePromote = "package.promote";
    public const string PackageQuarantine = "package.quarantine";
    public const string PackageDelete = "package.delete";
    public const string MirrorImport = "mirror.import";
    public const string MirrorOverlayManage = "mirror.overlay.manage";
    public const string WatcherManage = "watcher.manage";

    internal static readonly string[] OrderedSystemPermissions =
    [
        SystemSettingsManage,
        SystemUsersManage,
        SystemGroupsManage,
        SystemRolesManage,
        SystemFeedsCreate,
        SystemAuditRead,
        SystemWebhooksManage,
        SystemStorageManage,
        SystemProfilesManage,
    ];

    internal static readonly string[] OrderedFeedPermissions =
    [
        FeedRead,
        FeedManage,
        FeedTokensManage,
        PackageUpload,
        PackagePublish,
        PackageApprove,
        PackagePromote,
        PackageQuarantine,
        PackageDelete,
        MirrorImport,
        MirrorOverlayManage,
        WatcherManage,
    ];

    internal static readonly string[] OrderedAll = [.. OrderedSystemPermissions, .. OrderedFeedPermissions];

    public static FrozenSet<string> SystemPermissions { get; } =
        OrderedSystemPermissions.ToFrozenSet(StringComparer.Ordinal);

    public static FrozenSet<string> FeedPermissions { get; } =
        OrderedFeedPermissions.ToFrozenSet(StringComparer.Ordinal);

    public static FrozenSet<string> All { get; } =
        OrderedAll.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsSystemPermission(string permission) => SystemPermissions.Contains(permission);
    public static bool IsValid(string permission) => All.Contains(permission);
}
