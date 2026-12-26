using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Security;

namespace WingKitty.Core.Features.Rbac;

public sealed class RoleBindingService(
    AppDbContext db,
    IRbacService rbac,
    TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<RoleBindingDto>> ListBindingsAsync(CancellationToken cancellationToken = default) =>
        await db.RoleBindings
            .AsNoTracking()
            .OrderBy(b => b.ScopeType)
            .ThenBy(b => b.Role.Name)
            .Select(b => new RoleBindingDto(
                b.Id,
                b.RoleId,
                b.Role.Name,
                b.UserId,
                b.User != null ? b.User.Username : null,
                b.GroupId,
                b.Group != null ? b.Group.Name : null,
                b.ScopeType,
                b.FeedId,
                b.Feed != null ? b.Feed.Slug : null,
                b.PackagePrefix,
                b.CreatedAt))
            .ToListAsync(cancellationToken);

    public async Task<RoleBindingDto> CreateBindingAsync(
        Guid actorUserId,
        CreateRoleBindingCommand command,
        CancellationToken cancellationToken = default)
    {
        var roleId = command.RoleId;
        var userId = command.UserId;
        var groupId = command.GroupId;
        var scopeType = command.ScopeType;
        var feedId = command.FeedId;
        var packagePrefix = command.PackagePrefix;

        if (userId.HasValue == groupId.HasValue)
            throw new ArgumentException("Exactly one of UserId or GroupId must be provided.");

        var role = await db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Id == roleId, cancellationToken)
                   ?? throw new KeyNotFoundException($"Role '{roleId}' was not found.");

        switch (scopeType)
        {
            case RoleScopeType.Global:
                feedId = null;
                packagePrefix = null;
                break;
            case RoleScopeType.Feed:
                if (!feedId.HasValue)
                    throw new ArgumentException("FeedId is required when ScopeType is Feed.");

                packagePrefix = null;
                break;
            case RoleScopeType.PackagePrefix:
                if (!feedId.HasValue || string.IsNullOrWhiteSpace(packagePrefix))
                {
                    throw new ArgumentException(
                        "Both FeedId and PackagePrefix are required when ScopeType is PackagePrefix.");
                }

                packagePrefix = packagePrefix.Trim();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(command), scopeType, "Unsupported role scope type.");
        }

        if (!await rbac.CanGrantPermissionsAsync(actorUserId, role.Permissions, scopeType, feedId, packagePrefix,
                cancellationToken))
        {
            throw new UnauthorizedAccessException(
                "Privilege escalation denied: you cannot assign a role containing permissions you do not hold in this scope.");
        }

        string? username = null;
        string? groupName = null;
        if (userId.HasValue)
        {
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId.Value, cancellationToken)
                       ?? throw new KeyNotFoundException($"User '{userId}' was not found.");
            username = user.Username;
        }
        else if (groupId.HasValue)
        {
            var group = await db.Groups.AsNoTracking()
                            .FirstOrDefaultAsync(g => g.Id == groupId.Value, cancellationToken)
                        ?? throw new KeyNotFoundException($"Group '{groupId}' was not found.");
            groupName = group.Name;
        }

        string? feedSlug = null;
        if (feedId.HasValue)
        {
            var feed = await db.Feeds.AsNoTracking().FirstOrDefaultAsync(f => f.Id == feedId.Value, cancellationToken)
                       ?? throw new KeyNotFoundException($"Feed '{feedId}' was not found.");
            feedSlug = feed.Slug;
        }

        var existingCandidates = await db.RoleBindings
            .AsNoTracking()
            .Where(b =>
                b.RoleId == roleId &&
                b.UserId == userId &&
                b.GroupId == groupId &&
                b.ScopeType == scopeType &&
                b.FeedId == feedId)
            .Select(b => b.PackagePrefix)
            .ToListAsync(cancellationToken);

        var duplicateExists = existingCandidates.Any(p =>
            string.Equals(p?.Trim(), packagePrefix, StringComparison.OrdinalIgnoreCase));
        if (duplicateExists)
            throw new InvalidOperationException("An identical role binding already exists.");

        var binding = new RoleBinding
        {
            RoleId = roleId,
            UserId = userId,
            GroupId = groupId,
            ScopeType = scopeType,
            FeedId = feedId,
            PackagePrefix = packagePrefix,
            CreatedAt = timeProvider.GetUtcNow(),
        };

        db.RoleBindings.Add(binding);
        await db.SaveChangesAsync(cancellationToken);

        return new RoleBindingDto(
            binding.Id,
            binding.RoleId,
            role.Name,
            binding.UserId,
            username,
            binding.GroupId,
            groupName,
            binding.ScopeType,
            binding.FeedId,
            feedSlug,
            binding.PackagePrefix,
            binding.CreatedAt);
    }

    public async Task DeleteBindingAsync(Guid bindingId, CancellationToken cancellationToken = default)
    {
        var binding = await db.RoleBindings.FirstOrDefaultAsync(b => b.Id == bindingId, cancellationToken)
                      ?? throw new KeyNotFoundException($"Role binding '{bindingId}' was not found.");

        if (binding.RoleId == SystemRoles.SuperAdmin.Id && binding.ScopeType == RoleScopeType.Global)
        {
            var hasOtherActiveSuperAdmin = await db.RoleBindings
                .AsNoTracking()
                .AnyAsync(
                    b => b.Id != bindingId &&
                         b.RoleId == SystemRoles.SuperAdmin.Id &&
                         b.ScopeType == RoleScopeType.Global &&
                         ((b.UserId != null && b.User!.IsActive) ||
                          (b.GroupId != null && b.Group!.Members.Any(m => m.User.IsActive))),
                    cancellationToken);

            if (!hasOtherActiveSuperAdmin)
                throw new InvalidOperationException("Cannot delete the last active global SuperAdmin role binding.");
        }

        db.RoleBindings.Remove(binding);
        await db.SaveChangesAsync(cancellationToken);
    }
}
