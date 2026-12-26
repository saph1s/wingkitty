using WingKitty.Core.Data.Enums;
using WingKitty.Core.Security;

namespace WingKitty.Core.Features.Rbac;

public sealed record PermissionGrantSource(
    Guid BindingId,
    Guid RoleId,
    string RoleName,
    string SubjectType,
    string SubjectName,
    RoleScopeType ScopeType,
    Guid? FeedId,
    string? FeedSlug,
    string? PackagePrefix,
    string[] Permissions);

public sealed record EffectivePermissionsResult(
    Guid UserId,
    string Username,
    bool IsActive,
    IReadOnlyList<string> Groups,
    IReadOnlyList<string> EffectivePermissions,
    IReadOnlyList<PermissionGrantSource> MatchedBindings);

public sealed record PermissionCatalogItem(string Key, string Category, string Description);

public sealed record RoleDto(
    Guid Id,
    string Name,
    string? Description,
    bool IsSystem,
    string[] Permissions,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record GroupMemberDto(
    Guid UserId,
    string Username,
    string? DisplayName,
    bool IsActive,
    IdentitySource MembershipSource,
    DateTimeOffset AddedAt);

public sealed record GroupDto(
    Guid Id,
    string Name,
    string? Description,
    IdentitySource IdentitySource,
    string? ExternalId,
    int MemberCount,
    IReadOnlyList<GroupMemberDto> Members,
    DateTimeOffset CreatedAt);

public sealed record UserDto(
    Guid Id,
    string Username,
    string? Email,
    string? DisplayName,
    IdentitySource IdentitySource,
    bool IsActive,
    DateTimeOffset? DeactivatedAt,
    string[] Groups,
    DateTimeOffset CreatedAt);

public sealed record RoleBindingDto(
    Guid Id,
    Guid RoleId,
    string RoleName,
    Guid? UserId,
    string? Username,
    Guid? GroupId,
    string? GroupName,
    RoleScopeType ScopeType,
    Guid? FeedId,
    string? FeedSlug,
    string? PackagePrefix,
    DateTimeOffset CreatedAt);

public sealed record CreateRoleBindingCommand(
    Guid RoleId,
    Guid? UserId,
    Guid? GroupId,
    RoleScopeType ScopeType,
    Guid? FeedId,
    string? PackagePrefix);

public static class PermissionCatalog
{
    public static IReadOnlyList<PermissionCatalogItem> All { get; } =
    [
        new(Permissions.SystemSettingsManage, "System", "Manage global system settings and security configuration."),
        new(Permissions.SystemUsersManage, "System", "Create, activate, deactivate, and manage local users."),
        new(Permissions.SystemGroupsManage, "System", "Create and manage local groups and memberships."),
        new(Permissions.SystemRolesManage, "System", "Manage custom roles and role bindings."),
        new(Permissions.SystemFeedsCreate, "System", "Create new package feeds."),
        new(Permissions.SystemAuditRead, "System", "Inspect security and governance audit logs."),
        new(Permissions.SystemWebhooksManage, "System", "Configure webhooks and notification channels."),
        new(Permissions.SystemStorageManage, "System", "Manage blob storage, verification, and garbage collection."),
        new(Permissions.SystemProfilesManage, "System", "Manage workstation installation profiles."),
        new(Permissions.FeedRead, "Feed", "View feed configuration, packages, versions, and onboarding snippets."),
        new(Permissions.FeedManage, "Feed", "Edit feed settings, CIDR allowlists, and delete feeds."),
        new(Permissions.FeedTokensManage, "Feed", "Create, rotate, and revoke WinGet client feed tokens."),
        new(Permissions.PackageUpload, "Feed", "Upload installer binaries and create draft package versions."),
        new(Permissions.PackagePublish, "Feed",
            "Publish package versions directly (when 4-eyes approval is not required)."),
        new(Permissions.PackageApprove, "Feed", "Approve or reject pending package versions."),
        new(Permissions.PackagePromote, "Feed", "Promote package versions across feeds."),
        new(Permissions.PackageQuarantine, "Feed", "Quarantine or unquarantine package versions."),
        new(Permissions.PackageDelete, "Feed", "Delete packages and package versions."),
        new(Permissions.MirrorImport, "Feed", "Import packages from upstream mirrors."),
        new(Permissions.MirrorOverlayManage, "Feed", "Manage persistent corporate manifest overlays."),
        new(Permissions.WatcherManage, "Feed", "Configure automated upstream release watchers."),
    ];
}
