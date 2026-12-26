namespace WingKitty.Core.Security;

public sealed record SystemRoleDefinition(
    Guid Id,
    string Name,
    string Description,
    string[] Permissions);

/// <summary>
/// Deterministic built-in system roles seeded on initial database setup.
/// System roles cannot be deleted, but admins may clone them or create arbitrary custom roles.
/// </summary>
public static class SystemRoles
{
    public static readonly SystemRoleDefinition SuperAdmin = new(
        Guid.Parse("01900000-0000-7000-8000-000000000001"),
        "SuperAdmin",
        "Full unrestricted system and feed administration.",
        [.. Permissions.OrderedAll]);

    public static readonly SystemRoleDefinition FeedAdmin = new(
        Guid.Parse("01900000-0000-7000-8000-000000000002"),
        "FeedAdmin",
        "Full management of assigned feeds, packages, tokens, mirrors, and watchers.",
        [.. Permissions.OrderedFeedPermissions]);

    public static readonly SystemRoleDefinition Publisher = new(
        Guid.Parse("01900000-0000-7000-8000-000000000003"),
        "Publisher",
        "Upload, publish (where 4-eyes is not required), import mirrors, and manage overlays.",
        [
            Permissions.FeedRead,
            Permissions.PackageUpload,
            Permissions.PackagePublish,
            Permissions.MirrorImport,
            Permissions.MirrorOverlayManage,
            Permissions.WatcherManage,
        ]);

    public static readonly SystemRoleDefinition Approver = new(
        Guid.Parse("01900000-0000-7000-8000-000000000004"),
        "Approver",
        "Review, approve, promote, and quarantine package versions.",
        [
            Permissions.FeedRead,
            Permissions.PackageApprove,
            Permissions.PackagePromote,
            Permissions.PackageQuarantine,
        ]);

    public static readonly SystemRoleDefinition Auditor = new(
        Guid.Parse("01900000-0000-7000-8000-000000000005"),
        "Auditor",
        "Read-only access to feeds, packages, and audit logs.",
        [
            Permissions.FeedRead,
            Permissions.SystemAuditRead,
        ]);

    public static readonly SystemRoleDefinition Viewer = new(
        Guid.Parse("01900000-0000-7000-8000-000000000006"),
        "Viewer",
        "Read-only access to assigned feeds and packages.",
        [
            Permissions.FeedRead,
        ]);

    public static IReadOnlyList<SystemRoleDefinition> All { get; } =
    [
        SuperAdmin,
        FeedAdmin,
        Publisher,
        Approver,
        Auditor,
        Viewer,
    ];
}
