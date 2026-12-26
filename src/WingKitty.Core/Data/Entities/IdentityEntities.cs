using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Data.Entities;

public sealed class User
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Username { get; set; }
    public string? Email { get; set; }
    public string? DisplayName { get; set; }
    public string? ExternalId { get; set; }
    public IdentitySource IdentitySource { get; set; } = IdentitySource.Local;
    public string? PasswordHash { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset? DeactivatedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<GroupMember> GroupMemberships { get; set; } = [];
    public ICollection<RoleBinding> RoleBindings { get; set; } = [];
}

public sealed class Group
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public string? Description { get; set; }
    public string? ExternalId { get; set; }
    public IdentitySource IdentitySource { get; set; } = IdentitySource.Local;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<GroupMember> Members { get; set; } = [];
    public ICollection<RoleBinding> RoleBindings { get; set; } = [];
}

public sealed class GroupMember
{
    public Guid GroupId { get; set; }
    public Guid UserId { get; set; }
    public IdentitySource MembershipSource { get; set; } = IdentitySource.Local;
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    public Group Group { get; set; } = null!;
    public User User { get; set; } = null!;
}

public sealed class Role
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public string? Description { get; set; }
    public bool IsSystem { get; set; }
    public string[] Permissions { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<RoleBinding> Bindings { get; set; } = [];
}

public sealed class RoleBinding
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid RoleId { get; set; }
    public Guid? UserId { get; set; }
    public Guid? GroupId { get; set; }
    public RoleScopeType ScopeType { get; set; } = RoleScopeType.Global;
    public Guid? FeedId { get; set; }
    public string? PackagePrefix { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Role Role { get; set; } = null!;
    public User? User { get; set; }
    public Group? Group { get; set; }
    public Feed? Feed { get; set; }
}
