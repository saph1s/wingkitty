using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Options;
using WingKitty.Core.Security;

namespace WingKitty.Core.Features.Auth;

public sealed record AuthenticatedUser(
    Guid Id,
    string Username,
    string? Email,
    string? DisplayName,
    IdentitySource IdentitySource);

public sealed partial class AuthService(
    AppDbContext db,
    IPasswordHasher passwordHasher,
    IOptions<WingKittyOptions> options,
    TimeProvider timeProvider,
    ILogger<AuthService> logger)
{
    private const long BootstrapAdminAdvisoryLockId = 749182640192837466L;

    public async Task<bool> HasAnyUsersAsync(CancellationToken cancellationToken = default) =>
        await db.Users.AnyAsync(cancellationToken);

    public async Task<AuthenticatedUser?> GetUserProfileAsync(
        Guid userId,
        CancellationToken cancellationToken = default) =>
        await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId && u.IsActive)
            .Select(u => new AuthenticatedUser(u.Id, u.Username, u.Email, u.DisplayName, u.IdentitySource))
            .FirstOrDefaultAsync(cancellationToken);

    public async Task EnsureBootstrapAdminAsync(CancellationToken cancellationToken = default)
    {
        var authOptions = options.Value.Auth;
        if (string.IsNullOrWhiteSpace(authOptions.BootstrapAdminPassword))
            return;

        if (await db.Users.AnyAsync(cancellationToken))
            return;

        var username = string.IsNullOrWhiteSpace(authOptions.BootstrapAdminUsername)
            ? "admin"
            : authOptions.BootstrapAdminUsername.Trim();

        var created = await CreateInitialSuperAdminLockedAsync(
            username,
            authOptions.BootstrapAdminPassword,
            null,
            "Administrator",
            throwIfAlreadyExists: false,
            cancellationToken);

        if (created is not null)
            LogBootstrappedAdmin(logger, username);
    }

    public async Task<AuthenticatedUser> InitialSetupAdminAsync(
        string username,
        string password,
        string? email,
        string? displayName,
        CancellationToken cancellationToken = default) =>
        (await CreateInitialSuperAdminLockedAsync(
            username,
            password,
            email,
            displayName,
            throwIfAlreadyExists: true,
            cancellationToken))!;

    public async Task<AuthenticatedUser?> AuthenticateLocalAsync(
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return null;

        var trimmedUsername = username.Trim();
        var user = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(
                u => u.Username == trimmedUsername && u.IdentitySource == IdentitySource.Local,
                cancellationToken);

        if (user is null || !user.IsActive || string.IsNullOrWhiteSpace(user.PasswordHash))
            return null;

        if (!passwordHasher.VerifyPassword(password, user.PasswordHash))
            return null;

        return new AuthenticatedUser(user.Id, user.Username, user.Email, user.DisplayName, user.IdentitySource);
    }

    public async Task<AuthenticatedUser> SyncOidcUserAsync(
        string externalId,
        string username,
        string? email,
        string? displayName,
        IReadOnlyCollection<string> externalGroupNames,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        var now = timeProvider.GetUtcNow();
        var cleanExternalId = externalId.Trim();
        var cleanUsername = username.Trim();

        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var user = await db.Users
            .FirstOrDefaultAsync(
                u => u.IdentitySource == IdentitySource.Oidc && u.ExternalId == cleanExternalId,
                cancellationToken);

        if (user is null)
        {
            var finalUsername = cleanUsername;
            if (await db.Users.AnyAsync(u => u.Username == finalUsername, cancellationToken))
                finalUsername = $"{cleanUsername}_{Guid.NewGuid().ToString("N")[..6]}";

            user = new User
            {
                Username = finalUsername,
                Email = email?.Trim(),
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? cleanUsername : displayName.Trim(),
                ExternalId = cleanExternalId,
                IdentitySource = IdentitySource.Oidc,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Users.Add(user);
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            if (!user.IsActive)
                throw new UnauthorizedAccessException("User account is deactivated.");

            user.Email = email?.Trim() ?? user.Email;
            user.DisplayName = string.IsNullOrWhiteSpace(displayName) ? user.DisplayName : displayName.Trim();
            user.UpdatedAt = now;
        }

        var normalizedGroups = externalGroupNames
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var adminGroup = options.Value.Auth.Oidc.AdminGroup?.Trim();
        var targetOidcGroupIds = new HashSet<Guid>();
        foreach (var groupName in normalizedGroups)
        {
            var group = await db.Groups.FirstOrDefaultAsync(
                g => g.IdentitySource == IdentitySource.Oidc && g.ExternalId == groupName,
                cancellationToken);

            if (group is null)
            {
                // Reuse existing group by name only if it is already an OIDC group; otherwise namespace.
                var nameConflict = await db.Groups.AnyAsync(g => g.Name == groupName, cancellationToken);
                group = new Group
                {
                    Name = nameConflict ? $"oidc:{groupName}" : groupName,
                    Description = "Synchronized from OIDC identity provider.",
                    ExternalId = groupName,
                    IdentitySource = IdentitySource.Oidc,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.Groups.Add(group);
                await db.SaveChangesAsync(cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(adminGroup) &&
                string.Equals(groupName, adminGroup, StringComparison.OrdinalIgnoreCase))
            {
                var hasAdminBinding = await db.RoleBindings.AnyAsync(
                    b => b.RoleId == SystemRoles.SuperAdmin.Id &&
                         b.GroupId == group.Id &&
                         b.ScopeType == RoleScopeType.Global,
                    cancellationToken);

                if (!hasAdminBinding)
                {
                    db.RoleBindings.Add(new RoleBinding
                    {
                        RoleId = SystemRoles.SuperAdmin.Id,
                        GroupId = group.Id,
                        ScopeType = RoleScopeType.Global,
                        CreatedAt = now,
                    });
                }
            }

            targetOidcGroupIds.Add(group.Id);
        }

        var currentOidcMemberships = await db.GroupMembers
            .Where(gm => gm.UserId == user.Id && gm.MembershipSource == IdentitySource.Oidc)
            .ToListAsync(cancellationToken);

        foreach (var stale in currentOidcMemberships.Where(m => !targetOidcGroupIds.Contains(m.GroupId)))
            db.GroupMembers.Remove(stale);

        var existingIds = currentOidcMemberships.Select(m => m.GroupId).ToHashSet();
        foreach (var groupId in targetOidcGroupIds.Where(id => !existingIds.Contains(id)))
        {
            db.GroupMembers.Add(new GroupMember
            {
                GroupId = groupId,
                UserId = user.Id,
                MembershipSource = IdentitySource.Oidc,
                AddedAt = now,
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        return new AuthenticatedUser(user.Id, user.Username, user.Email, user.DisplayName, user.IdentitySource);
    }

    private async Task<AuthenticatedUser?> CreateInitialSuperAdminLockedAsync(
        string username,
        string password,
        string? email,
        string? displayName,
        bool throwIfAlreadyExists,
        CancellationToken cancellationToken)
    {
        var useTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null;
        await using var tx = useTransaction
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        if (useTransaction)
        {
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock({BootstrapAdminAdvisoryLockId})",
                cancellationToken);
        }

        if (await db.Users.AnyAsync(cancellationToken))
        {
            if (tx is not null)
                await tx.CommitAsync(cancellationToken);

            if (throwIfAlreadyExists)
                throw new InvalidOperationException("Initial administrator setup has already been completed.");

            return null;
        }

        var created = await CreateInitialSuperAdminCoreAsync(username, password, email, displayName, cancellationToken);
        if (tx is not null)
            await tx.CommitAsync(cancellationToken);

        return created;
    }

    private async Task<AuthenticatedUser> CreateInitialSuperAdminCoreAsync(
        string username,
        string password,
        string? email,
        string? displayName,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var user = new User
        {
            Username = username.Trim(),
            Email = email?.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? username.Trim() : displayName.Trim(),
            IdentitySource = IdentitySource.Local,
            PasswordHash = passwordHasher.HashPassword(password),
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var binding = new RoleBinding
        {
            RoleId = SystemRoles.SuperAdmin.Id,
            UserId = user.Id,
            ScopeType = RoleScopeType.Global,
            CreatedAt = now,
        };

        db.Users.Add(user);
        db.RoleBindings.Add(binding);
        await db.SaveChangesAsync(cancellationToken);

        return new AuthenticatedUser(user.Id, user.Username, user.Email, user.DisplayName, user.IdentitySource);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Bootstrapped initial local SuperAdmin user '{Username}'")]
    private static partial void LogBootstrappedAdmin(ILogger logger, string username);
}
