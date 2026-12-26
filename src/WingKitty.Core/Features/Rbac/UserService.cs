using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Security;

namespace WingKitty.Core.Features.Rbac;

public sealed class UserService(
    AppDbContext db,
    IPasswordHasher passwordHasher,
    IRbacService rbac,
    TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<UserDto>> ListUsersAsync(CancellationToken cancellationToken = default) =>
        await db.Users
            .AsNoTracking()
            .OrderBy(u => u.Username)
            .Select(u => new UserDto(
                u.Id,
                u.Username,
                u.Email,
                u.DisplayName,
                u.IdentitySource,
                u.IsActive,
                u.DeactivatedAt,
                u.GroupMemberships.Select(gm => gm.Group.Name).OrderBy(n => n).ToArray(),
                u.CreatedAt))
            .ToListAsync(cancellationToken);

    public async Task<UserDto> CreateLocalUserAsync(
        string username,
        string password,
        string? email,
        string? displayName,
        CancellationToken cancellationToken = default)
    {
        var normalized = username.Trim();
        var exists = await db.Users.AnyAsync(u => u.Username == normalized, cancellationToken);
        if (exists)
            throw new InvalidOperationException($"User '{normalized}' already exists.");

        var now = timeProvider.GetUtcNow();
        var user = new User
        {
            Username = normalized,
            Email = email?.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? normalized : displayName.Trim(),
            IdentitySource = IdentitySource.Local,
            PasswordHash = passwordHasher.HashPassword(password),
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.Users.Add(user);
        await db.SaveChangesAsync(cancellationToken);

        return new UserDto(
            user.Id,
            user.Username,
            user.Email,
            user.DisplayName,
            user.IdentitySource,
            user.IsActive,
            user.DeactivatedAt,
            [],
            user.CreatedAt);
    }

    public async Task<UserDto> UpdateUserAsync(
        Guid actorUserId,
        Guid userId,
        bool? isActive,
        string? email,
        string? displayName,
        string? newPassword,
        CancellationToken cancellationToken = default)
    {
        var user = await db.Users
                       .Include(u => u.GroupMemberships)
                       .ThenInclude(gm => gm.Group)
                       .OrderBy(u => u.Id)
                       .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken)
                   ?? throw new KeyNotFoundException($"User '{userId}' was not found.");

        if (isActive == false && userId == actorUserId)
            throw new InvalidOperationException("You cannot deactivate your own active account.");

        if (userId != actorUserId && !await rbac.CanManageSubjectAsync(actorUserId, userId, null, cancellationToken))
        {
            throw new UnauthorizedAccessException(
                "Privilege escalation denied: you cannot modify an account that holds permissions you do not hold.");
        }

        if (isActive == false && user.IsActive)
        {
            var otherActiveSuperAdminExists = await db.RoleBindings
                .AsNoTracking()
                .AnyAsync(
                    b => b.RoleId == SystemRoles.SuperAdmin.Id &&
                         b.ScopeType == RoleScopeType.Global &&
                         ((b.UserId != null && b.UserId != userId && b.User!.IsActive) ||
                          (b.GroupId != null && b.Group!.Members.Any(m => m.UserId != userId && m.User.IsActive))),
                    cancellationToken);

            if (!otherActiveSuperAdminExists)
                throw new InvalidOperationException("Cannot deactivate the last active global SuperAdmin user.");
        }

        var now = timeProvider.GetUtcNow();
        if (isActive.HasValue && user.IsActive != isActive.Value)
        {
            user.IsActive = isActive.Value;
            user.DeactivatedAt = isActive.Value ? null : now;
        }

        if (email is not null)
            user.Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();

        if (displayName is not null)
            user.DisplayName = string.IsNullOrWhiteSpace(displayName) ? user.Username : displayName.Trim();

        if (!string.IsNullOrWhiteSpace(newPassword))
        {
            if (user.IdentitySource != IdentitySource.Local)
                throw new InvalidOperationException("Passwords can only be changed for local accounts.");

            user.PasswordHash = passwordHasher.HashPassword(newPassword);
        }

        user.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        return new UserDto(
            user.Id,
            user.Username,
            user.Email,
            user.DisplayName,
            user.IdentitySource,
            user.IsActive,
            user.DeactivatedAt,
            user.GroupMemberships.Select(gm => gm.Group.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            user.CreatedAt);
    }
}
