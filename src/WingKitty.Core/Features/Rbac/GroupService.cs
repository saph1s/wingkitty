using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Features.Rbac;

public sealed class GroupService(AppDbContext db, IRbacService rbac, TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<GroupDto>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        var groups = await db.Groups
            .AsNoTracking()
            .OrderBy(g => g.Name)
            .Select(g => new
            {
                g.Id,
                g.Name,
                g.Description,
                g.IdentitySource,
                g.ExternalId,
                g.CreatedAt,
                Members = g.Members
                    .OrderBy(m => m.User.Username)
                    .Select(m => new GroupMemberDto(
                        m.UserId,
                        m.User.Username,
                        m.User.DisplayName,
                        m.User.IsActive,
                        m.MembershipSource,
                        m.AddedAt))
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        return groups.Select(g => new GroupDto(
            g.Id,
            g.Name,
            g.Description,
            g.IdentitySource,
            g.ExternalId,
            g.Members.Count,
            g.Members,
            g.CreatedAt)).ToArray();
    }

    public async Task<GroupDto> CreateLocalGroupAsync(
        string name,
        string? description,
        CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        var exists = await db.Groups.AnyAsync(g => g.Name == trimmed, cancellationToken);
        if (exists)
            throw new InvalidOperationException($"Group '{trimmed}' already exists.");

        var now = timeProvider.GetUtcNow();
        var group = new Group
        {
            Name = trimmed,
            Description = description?.Trim(),
            IdentitySource = IdentitySource.Local,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.Groups.Add(group);
        await db.SaveChangesAsync(cancellationToken);

        return new GroupDto(group.Id, group.Name, group.Description, group.IdentitySource, group.ExternalId, 0, [],
            group.CreatedAt);
    }

    public async Task<GroupDto> UpdateLocalGroupAsync(
        Guid groupId,
        string name,
        string? description,
        CancellationToken cancellationToken = default)
    {
        var group = await db.Groups
                        .Include(g => g.Members)
                        .ThenInclude(m => m.User)
                        .OrderBy(g => g.Id)
                        .FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Group '{groupId}' was not found.");

        if (group.IdentitySource != IdentitySource.Local)
        {
            throw new InvalidOperationException(
                "External identity groups are synchronized automatically and cannot be renamed.");
        }

        var trimmed = name.Trim();
        var duplicate = await db.Groups.AnyAsync(g => g.Id != groupId && g.Name == trimmed, cancellationToken);
        if (duplicate)
            throw new InvalidOperationException($"Group '{trimmed}' already exists.");

        group.Name = trimmed;
        group.Description = description?.Trim();
        group.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        var members = group.Members
            .OrderBy(m => m.User.Username)
            .Select(m => new GroupMemberDto(
                m.UserId,
                m.User.Username,
                m.User.DisplayName,
                m.User.IsActive,
                m.MembershipSource,
                m.AddedAt))
            .ToArray();

        return new GroupDto(
            group.Id,
            group.Name,
            group.Description,
            group.IdentitySource,
            group.ExternalId,
            members.Length,
            members,
            group.CreatedAt);
    }

    public async Task DeleteGroupAsync(Guid actorUserId, Guid groupId, CancellationToken cancellationToken = default)
    {
        var group = await db.Groups.FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Group '{groupId}' was not found.");

        if (group.IdentitySource != IdentitySource.Local)
            throw new InvalidOperationException("Externally managed groups cannot be deleted manually.");

        if (!await rbac.CanManageSubjectAsync(actorUserId, null, groupId, cancellationToken))
        {
            throw new UnauthorizedAccessException(
                "Privilege escalation denied: group holds permissions you do not hold.");
        }

        db.Groups.Remove(group);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task AddLocalGroupMemberAsync(
        Guid actorUserId,
        Guid groupId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var group = await db.Groups.FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Group '{groupId}' was not found.");

        if (group.IdentitySource != IdentitySource.Local)
            throw new InvalidOperationException("Membership of external OIDC/SCIM/LDAP groups is read-only.");

        if (!await rbac.CanManageSubjectAsync(actorUserId, null, groupId, cancellationToken))
        {
            throw new UnauthorizedAccessException(
                "Privilege escalation denied: cannot add members to a group holding permissions you do not hold.");
        }

        var userExists = await db.Users.AnyAsync(u => u.Id == userId, cancellationToken);
        if (!userExists)
            throw new KeyNotFoundException($"User '{userId}' was not found.");

        var exists =
            await db.GroupMembers.AnyAsync(gm => gm.GroupId == groupId && gm.UserId == userId, cancellationToken);
        if (exists)
            return;

        db.GroupMembers.Add(new GroupMember
        {
            GroupId = groupId,
            UserId = userId,
            MembershipSource = IdentitySource.Local,
            AddedAt = timeProvider.GetUtcNow(),
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveLocalGroupMemberAsync(
        Guid actorUserId,
        Guid groupId,
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var group = await db.Groups.FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Group '{groupId}' was not found.");

        if (group.IdentitySource != IdentitySource.Local)
            throw new InvalidOperationException("Membership of external OIDC/SCIM/LDAP groups is read-only.");

        if (!await rbac.CanManageSubjectAsync(actorUserId, null, groupId, cancellationToken))
        {
            throw new UnauthorizedAccessException(
                "Privilege escalation denied: cannot modify membership of a group holding permissions you do not hold.");
        }

        var member = await db.GroupMembers.FirstOrDefaultAsync(
            gm => gm.GroupId == groupId && gm.UserId == userId,
            cancellationToken);
        if (member is null)
            return;

        db.GroupMembers.Remove(member);
        await db.SaveChangesAsync(cancellationToken);
    }
}
