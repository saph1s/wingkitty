using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Security;

namespace WingKitty.Core.Features.Rbac;

public sealed class RoleService(
    AppDbContext db,
    IRbacService rbac,
    TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<RoleDto>> ListRolesAsync(CancellationToken cancellationToken = default) =>
        await db.Roles
            .AsNoTracking()
            .OrderByDescending(r => r.IsSystem)
            .ThenBy(r => r.Name)
            .Select(r => new RoleDto(
                r.Id,
                r.Name,
                r.Description,
                r.IsSystem,
                r.Permissions,
                r.CreatedAt,
                r.UpdatedAt))
            .ToListAsync(cancellationToken);

    public async Task<RoleDto> CreateRoleAsync(
        Guid actorUserId,
        string name,
        string? description,
        IReadOnlyList<string> permissions,
        CancellationToken cancellationToken = default)
    {
        var normalizedPermissions = ValidateAndNormalizePermissions(permissions);

        if (!await rbac.CanGrantPermissionsAsync(
                actorUserId,
                normalizedPermissions,
                RoleScopeType.Global,
                null,
                null,
                cancellationToken))
        {
            throw new UnauthorizedAccessException(
                "Cannot create a role containing permissions you do not hold globally.");
        }

        var trimmedName = name.Trim();
        var exists = await db.Roles.AnyAsync(r => r.Name == trimmedName, cancellationToken);
        if (exists)
            throw new InvalidOperationException($"Role '{trimmedName}' already exists.");

        var now = timeProvider.GetUtcNow();
        var role = new Role
        {
            Name = trimmedName,
            Description = description?.Trim(),
            IsSystem = false,
            Permissions = normalizedPermissions,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.Roles.Add(role);
        await db.SaveChangesAsync(cancellationToken);

        return new RoleDto(role.Id, role.Name, role.Description, role.IsSystem, role.Permissions, role.CreatedAt,
            role.UpdatedAt);
    }

    public async Task<RoleDto> UpdateRoleAsync(
        Guid actorUserId,
        Guid roleId,
        string name,
        string? description,
        IReadOnlyList<string> permissions,
        CancellationToken cancellationToken = default)
    {
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, cancellationToken)
                   ?? throw new KeyNotFoundException($"Role '{roleId}' was not found.");

        if (role.IsSystem)
            throw new InvalidOperationException("Built-in system roles cannot be modified. Clone the role instead.");

        var normalizedPermissions = ValidateAndNormalizePermissions(permissions);

        if (!await rbac.CanGrantPermissionsAsync(
                actorUserId,
                normalizedPermissions,
                RoleScopeType.Global,
                null,
                null,
                cancellationToken))
        {
            throw new UnauthorizedAccessException("Cannot assign permissions you do not hold globally.");
        }

        var trimmedName = name.Trim();
        var duplicate = await db.Roles.AnyAsync(r => r.Id != roleId && r.Name == trimmedName, cancellationToken);
        if (duplicate)
            throw new InvalidOperationException($"Role '{trimmedName}' already exists.");

        role.Name = trimmedName;
        role.Description = description?.Trim();
        role.Permissions = normalizedPermissions;
        role.UpdatedAt = timeProvider.GetUtcNow();

        await db.SaveChangesAsync(cancellationToken);
        return new RoleDto(role.Id, role.Name, role.Description, role.IsSystem, role.Permissions, role.CreatedAt,
            role.UpdatedAt);
    }

    public async Task DeleteRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
    {
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Id == roleId, cancellationToken)
                   ?? throw new KeyNotFoundException($"Role '{roleId}' was not found.");

        if (role.IsSystem)
            throw new InvalidOperationException("Built-in system roles cannot be deleted.");

        db.Roles.Remove(role);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string[] ValidateAndNormalizePermissions(IReadOnlyList<string> permissions)
    {
        if (permissions.Count == 0)
            throw new ArgumentException("A role must contain at least one permission.");

        var normalized = permissions
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var unknown = normalized.Where(p => !Permissions.IsValid(p)).ToArray();
        if (unknown.Length > 0)
            throw new ArgumentException($"Unknown permission key(s): {string.Join(", ", unknown)}");

        return normalized;
    }
}
