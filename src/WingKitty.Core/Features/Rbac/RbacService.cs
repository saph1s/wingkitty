using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Security;

namespace WingKitty.Core.Features.Rbac;

public sealed record FeedCatalogAccess(
    bool Allowed,
    bool HasFullFeedRead,
    IReadOnlyList<string> ReadablePackagePrefixes,
    bool IncludeUnpublished,
    IReadOnlyList<string>? UnpublishedPackagePrefixes = null);

public sealed record ApprovalScopeFilter(
    bool HasGlobalApproval,
    HashSet<Guid> FullFeedIds,
    Dictionary<Guid, IReadOnlyList<string>> PrefixScopedFeeds)
{
    public bool HasAnyScope => HasGlobalApproval || FullFeedIds.Count > 0 || PrefixScopedFeeds.Count > 0;
}

public interface IRbacService
{
    Task<bool> HasPermissionAsync(
        Guid userId,
        string permission,
        Guid? feedId = null,
        string? packageIdentifier = null,
        CancellationToken cancellationToken = default);

    Task<bool> HasAnyFeedScopePermissionAsync(
        Guid userId,
        string permission,
        Guid feedId,
        CancellationToken cancellationToken = default);

    Task<bool> HasPermissionAnywhereAsync(
        Guid userId,
        string permission,
        CancellationToken cancellationToken = default);

    Task<FeedCatalogAccess> GetFeedCatalogAccessAsync(
        Guid? userId,
        Guid feedId,
        bool allowAnonymousCatalog,
        CancellationToken cancellationToken = default);

    Task<EffectivePermissionsResult?> GetEffectivePermissionsAsync(
        Guid userId,
        Guid? feedId = null,
        string? packageIdentifier = null,
        CancellationToken cancellationToken = default);

    Task<bool> CanGrantPermissionsAsync(
        Guid grantorUserId,
        IEnumerable<string> permissions,
        RoleScopeType scopeType,
        Guid? feedId = null,
        string? packagePrefix = null,
        CancellationToken cancellationToken = default);

    Task<bool> CanManageSubjectAsync(
        Guid actorUserId,
        Guid? targetUserId,
        Guid? targetGroupId,
        CancellationToken cancellationToken = default);

    Task<HashSet<Guid>> GetReadableFeedIdsAsync(
        Guid? userId,
        CancellationToken cancellationToken = default);

    Task<ApprovalScopeFilter> GetApprovalScopesAsync(
        Guid userId,
        CancellationToken cancellationToken = default);
}

public sealed class RbacService(AppDbContext db) : IRbacService
{
    public async Task<bool> HasPermissionAsync(
        Guid userId,
        string permission,
        Guid? feedId = null,
        string? packageIdentifier = null,
        CancellationToken cancellationToken = default)
    {
        if (!Permissions.IsValid(permission))
            return false;

        var effective = await GetEffectivePermissionsAsync(userId, feedId, packageIdentifier, cancellationToken);
        return effective is { IsActive: true } &&
               effective.EffectivePermissions.Contains(permission, StringComparer.Ordinal);
    }

    public async Task<bool> HasAnyFeedScopePermissionAsync(
        Guid userId,
        string permission,
        Guid feedId,
        CancellationToken cancellationToken = default)
    {
        if (!Permissions.IsValid(permission) || Permissions.IsSystemPermission(permission))
            return false;

        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId && u.IsActive)
            .OrderBy(u => u.Id)
            .Select(u => new { GroupIds = u.GroupMemberships.Select(gm => gm.GroupId).ToList() })
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null)
            return false;

        var bindings = await db.RoleBindings
            .AsNoTracking()
            .Where(b =>
                (b.UserId == userId || (b.GroupId != null && user.GroupIds.Contains(b.GroupId.Value))) &&
                (b.ScopeType == RoleScopeType.Global || b.FeedId == feedId))
            .Select(b => new { b.ScopeType, b.PackagePrefix, b.Role.Permissions })
            .ToListAsync(cancellationToken);

        return bindings.Any(b =>
            (b.ScopeType == RoleScopeType.Global ||
             b.ScopeType == RoleScopeType.Feed ||
             (b.ScopeType == RoleScopeType.PackagePrefix && !string.IsNullOrWhiteSpace(b.PackagePrefix))) &&
            b.Permissions.Contains(permission, StringComparer.Ordinal));
    }

    public async Task<bool> HasPermissionAnywhereAsync(
        Guid userId,
        string permission,
        CancellationToken cancellationToken = default)
    {
        if (!Permissions.IsValid(permission))
            return false;

        var groupIds = await GetActiveUserGroupIdsAsync(userId, cancellationToken);
        if (groupIds is null)
            return false;

        var isSystem = Permissions.IsSystemPermission(permission);
        var bindings = await db.RoleBindings
            .AsNoTracking()
            .Where(b =>
                (b.UserId == userId || (b.GroupId != null && groupIds.Contains(b.GroupId.Value))) &&
                (!isSystem || b.ScopeType == RoleScopeType.Global))
            .Select(b => new { b.ScopeType, b.FeedId, b.PackagePrefix, b.Role.Permissions })
            .ToListAsync(cancellationToken);

        return bindings.Any(b =>
            (b.ScopeType == RoleScopeType.Global ||
             (b.FeedId.HasValue &&
              (b.ScopeType == RoleScopeType.Feed ||
               (b.ScopeType == RoleScopeType.PackagePrefix && !string.IsNullOrWhiteSpace(b.PackagePrefix))))) &&
            b.Permissions.Contains(permission, StringComparer.Ordinal));
    }

    private static readonly string[] UnpublishedCatalogPermissions =
    [
        Permissions.PackageUpload,
        Permissions.PackagePublish,
        Permissions.PackageApprove,
        Permissions.PackageQuarantine,
        Permissions.FeedManage,
    ];

    public async Task<ApprovalScopeFilter> GetApprovalScopesAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var groupIds = await GetActiveUserGroupIdsAsync(userId, cancellationToken);
        if (groupIds is null)
            return new ApprovalScopeFilter(false, [], []);

        var bindings = await db.RoleBindings
            .AsNoTracking()
            .Where(b => b.UserId == userId || (b.GroupId != null && groupIds.Contains(b.GroupId.Value)))
            .Select(b => new ScopedBindingProjection(b.ScopeType, b.FeedId, b.PackagePrefix, b.Role.Permissions))
            .ToListAsync(cancellationToken);

        return BuildApprovalScopeFilter(bindings);
    }

    public async Task<FeedCatalogAccess> GetFeedCatalogAccessAsync(
        Guid? userId,
        Guid feedId,
        bool allowAnonymousCatalog,
        CancellationToken cancellationToken = default)
    {
        if (!userId.HasValue)
            return new FeedCatalogAccess(allowAnonymousCatalog, allowAnonymousCatalog, [], false);

        var groupIds = await GetActiveUserGroupIdsAsync(userId.Value, cancellationToken);
        if (groupIds is null)
            return new FeedCatalogAccess(allowAnonymousCatalog, allowAnonymousCatalog, [], false);

        var bindings = await db.RoleBindings
            .AsNoTracking()
            .Where(b =>
                (b.UserId == userId.Value || (b.GroupId != null && groupIds.Contains(b.GroupId.Value))) &&
                (b.ScopeType == RoleScopeType.Global || b.FeedId == feedId))
            .Select(b => new ScopedBindingProjection(b.ScopeType, b.FeedId, b.PackagePrefix, b.Role.Permissions))
            .ToListAsync(cancellationToken);

        return BuildFeedCatalogAccess(bindings, allowAnonymousCatalog);
    }

    private async Task<List<Guid>?> GetActiveUserGroupIdsAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId && u.IsActive)
            .OrderBy(u => u.Id)
            .Select(u => new { GroupIds = u.GroupMemberships.Select(gm => gm.GroupId).ToList() })
            .FirstOrDefaultAsync(cancellationToken);

        return user?.GroupIds;
    }

    private static ApprovalScopeFilter BuildApprovalScopeFilter(List<ScopedBindingProjection> bindings)
    {
        var fullFeeds = new HashSet<Guid>();
        var prefixMap = new Dictionary<Guid, HashSet<string>>();

        foreach (var b in bindings.Where(HasApprovalPermission))
        {
            if (b.ScopeType == RoleScopeType.Global)
                return new ApprovalScopeFilter(true, fullFeeds, new Dictionary<Guid, IReadOnlyList<string>>());

            if (!b.FeedId.HasValue)
                continue;

            RegisterApprovalBinding(b, b.FeedId.Value, fullFeeds, prefixMap);
        }

        var prefixes = prefixMap
            .Where(kv => !fullFeeds.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.ToArray());

        return new ApprovalScopeFilter(false, fullFeeds, prefixes);
    }

    private static bool HasApprovalPermission(ScopedBindingProjection binding) =>
        binding.Permissions.Contains(Permissions.PackageApprove, StringComparer.Ordinal) ||
        binding.Permissions.Contains(Permissions.FeedManage, StringComparer.Ordinal);

    private static void RegisterApprovalBinding(
        ScopedBindingProjection binding,
        Guid feedId,
        HashSet<Guid> fullFeeds,
        Dictionary<Guid, HashSet<string>> prefixMap)
    {
        if (binding.ScopeType == RoleScopeType.Feed)
        {
            fullFeeds.Add(feedId);
            return;
        }

        if (string.IsNullOrWhiteSpace(binding.PackagePrefix))
            return;

        if (!prefixMap.TryGetValue(feedId, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            prefixMap[feedId] = set;
        }

        set.Add(binding.PackagePrefix.Trim());
    }

    private static FeedCatalogAccess BuildFeedCatalogAccess(
        List<ScopedBindingProjection> bindings,
        bool allowAnonymousCatalog)
    {
        var hasFullRead = allowAnonymousCatalog;
        var hasFullUnpublished = false;
        var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unpublishedPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var b in bindings)
        {
            ApplyCatalogReadScope(b, ref hasFullRead, prefixes);
            var grantsUnpublished = UnpublishedCatalogPermissions.Any(p =>
                b.Permissions.Contains(p, StringComparer.Ordinal));
            if (!grantsUnpublished)
                continue;

            if (b.ScopeType is RoleScopeType.Global or RoleScopeType.Feed)
                hasFullUnpublished = true;
            else if (!string.IsNullOrWhiteSpace(b.PackagePrefix))
                unpublishedPrefixes.Add(b.PackagePrefix.Trim());
        }

        var allowed = hasFullRead || prefixes.Count > 0;
        return new FeedCatalogAccess(
            allowed,
            hasFullRead,
            hasFullRead ? [] : [.. prefixes],
            allowed && hasFullUnpublished,
            allowed && !hasFullUnpublished ? [.. unpublishedPrefixes] : []);
    }

    private static void ApplyCatalogReadScope(
        ScopedBindingProjection binding,
        ref bool hasFullRead,
        HashSet<string> prefixes)
    {
        if (!binding.Permissions.Contains(Permissions.FeedRead, StringComparer.Ordinal))
            return;

        if (binding.ScopeType is RoleScopeType.Global or RoleScopeType.Feed)
            hasFullRead = true;
        else if (!string.IsNullOrWhiteSpace(binding.PackagePrefix))
            prefixes.Add(binding.PackagePrefix.Trim());
    }

    private sealed record ScopedBindingProjection(
        RoleScopeType ScopeType,
        Guid? FeedId,
        string? PackagePrefix,
        string[] Permissions);

    public async Task<EffectivePermissionsResult?> GetEffectivePermissionsAsync(
        Guid userId,
        Guid? feedId = null,
        string? packageIdentifier = null,
        CancellationToken cancellationToken = default)
    {
        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .OrderBy(u => u.Id)
            .Select(u => new
            {
                u.Id,
                u.Username,
                u.IsActive,
                Groups = u.GroupMemberships.Select(gm => new { gm.GroupId, gm.Group.Name }).ToList(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null)
            return null;

        var groupNames = user.Groups.Select(g => g.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!user.IsActive)
            return new EffectivePermissionsResult(user.Id, user.Username, false, groupNames, [], []);

        var groupIds = user.Groups.Select(g => g.GroupId).ToArray();
        var bindings = await db.RoleBindings
            .AsNoTracking()
            .Where(b => b.UserId == userId || (b.GroupId != null && groupIds.Contains(b.GroupId.Value)))
            .Select(b => new
            {
                b.Id,
                b.RoleId,
                RoleName = b.Role.Name,
                RolePermissions = b.Role.Permissions,
                b.UserId,
                b.GroupId,
                GroupName = b.Group != null ? b.Group.Name : null,
                b.ScopeType,
                b.FeedId,
                FeedSlug = b.Feed != null ? b.Feed.Slug : null,
                b.PackagePrefix,
            })
            .ToListAsync(cancellationToken);

        var effectiveSet = new HashSet<string>(StringComparer.Ordinal);
        var matched = new List<PermissionGrantSource>();

        foreach (var b in bindings)
        {
            if (!BindingApplies(b.ScopeType, b.FeedId, b.PackagePrefix, feedId, packageIdentifier))
                continue;

            var granted = b.RolePermissions
                .Where(p => Permissions.IsValid(p) &&
                            (!Permissions.IsSystemPermission(p) || b.ScopeType == RoleScopeType.Global))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();

            if (granted.Length == 0)
                continue;

            foreach (var p in granted)
                effectiveSet.Add(p);

            matched.Add(new PermissionGrantSource(
                b.Id,
                b.RoleId,
                b.RoleName,
                b.UserId.HasValue ? "User" : "Group",
                b.UserId.HasValue ? user.Username : (b.GroupName ?? b.GroupId.ToString() ?? string.Empty),
                b.ScopeType,
                b.FeedId,
                b.FeedSlug,
                b.PackagePrefix,
                granted));
        }

        return new EffectivePermissionsResult(
            user.Id,
            user.Username,
            true,
            groupNames,
            effectiveSet.Order(StringComparer.Ordinal).ToArray(),
            matched);
    }

    public async Task<bool> CanGrantPermissionsAsync(
        Guid grantorUserId,
        IEnumerable<string> permissions,
        RoleScopeType scopeType,
        Guid? feedId = null,
        string? packagePrefix = null,
        CancellationToken cancellationToken = default)
    {
        var requested = permissions.Distinct(StringComparer.Ordinal).ToArray();
        if (requested.Any(p => !Permissions.IsValid(p)))
            return false;

        // System permissions may only be granted at Global scope.
        if (scopeType != RoleScopeType.Global && requested.Any(Permissions.IsSystemPermission))
            return false;

        var grantor = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == grantorUserId && u.IsActive)
            .OrderBy(u => u.Id)
            .Select(u => new { GroupIds = u.GroupMemberships.Select(gm => gm.GroupId).ToList() })
            .FirstOrDefaultAsync(cancellationToken);

        if (grantor is null)
            return false;

        if (requested.Length == 0)
            return true;

        var grantorBindings = await db.RoleBindings
            .AsNoTracking()
            .Where(b => b.UserId == grantorUserId || (b.GroupId != null && grantor.GroupIds.Contains(b.GroupId.Value)))
            .Select(b => new
            {
                b.ScopeType,
                b.FeedId,
                b.PackagePrefix,
                b.Role.Permissions,
            })
            .ToListAsync(cancellationToken);

        var coveredPerms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in grantorBindings)
        {
            if (!BindingCoversScope(b.ScopeType, b.FeedId, b.PackagePrefix, scopeType, feedId, packagePrefix))
                continue;

            coveredPerms.UnionWith(b.Permissions.Where(p =>
                Permissions.IsValid(p) &&
                (!Permissions.IsSystemPermission(p) || b.ScopeType == RoleScopeType.Global)));
        }

        return requested.All(coveredPerms.Contains);
    }

    public async Task<bool> CanManageSubjectAsync(
        Guid actorUserId,
        Guid? targetUserId,
        Guid? targetGroupId,
        CancellationToken cancellationToken = default)
    {
        if (targetUserId.HasValue == targetGroupId.HasValue)
            return false;

        var actorActive = await db.Users
            .AsNoTracking()
            .AnyAsync(u => u.Id == actorUserId && u.IsActive, cancellationToken);
        if (!actorActive)
            return false;

        List<(RoleScopeType ScopeType, Guid? FeedId, string? PackagePrefix, string[] Permissions)> subjectBindings;

        if (targetUserId.HasValue)
        {
            var targetGroupIds = await db.GroupMembers
                .AsNoTracking()
                .Where(gm => gm.UserId == targetUserId.Value)
                .Select(gm => gm.GroupId)
                .ToListAsync(cancellationToken);

            var rows = await db.RoleBindings
                .AsNoTracking()
                .Where(b => b.UserId == targetUserId.Value ||
                            (b.GroupId != null && targetGroupIds.Contains(b.GroupId.Value)))
                .Select(b => new { b.ScopeType, b.FeedId, b.PackagePrefix, b.Role.Permissions })
                .ToListAsync(cancellationToken);

            subjectBindings = rows.Select(r => (r.ScopeType, r.FeedId, r.PackagePrefix, r.Permissions)).ToList();
        }
        else
        {
            var rows = await db.RoleBindings
                .AsNoTracking()
                .Where(b => b.GroupId == targetGroupId!.Value)
                .Select(b => new { b.ScopeType, b.FeedId, b.PackagePrefix, b.Role.Permissions })
                .ToListAsync(cancellationToken);

            subjectBindings = rows.Select(r => (r.ScopeType, r.FeedId, r.PackagePrefix, r.Permissions)).ToList();
        }

        foreach (var binding in subjectBindings)
        {
            var effectivePerms = binding.Permissions
                .Where(p => Permissions.IsValid(p) &&
                            (!Permissions.IsSystemPermission(p) || binding.ScopeType == RoleScopeType.Global))
                .ToArray();

            if (effectivePerms.Length == 0)
                continue;

            if (!await CanGrantPermissionsAsync(
                    actorUserId,
                    effectivePerms,
                    binding.ScopeType,
                    binding.FeedId,
                    binding.PackagePrefix,
                    cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    public async Task<HashSet<Guid>> GetReadableFeedIdsAsync(
        Guid? userId,
        CancellationToken cancellationToken = default)
    {
        var anonFeedIds = await db.Feeds
            .AsNoTracking()
            .Where(f => f.AllowAnonymousCatalog)
            .Select(f => f.Id)
            .ToListAsync(cancellationToken);

        var result = anonFeedIds.ToHashSet();
        if (!userId.HasValue)
            return result;

        var user = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId.Value && u.IsActive)
            .OrderBy(u => u.Id)
            .Select(u => new
            {
                GroupIds = u.GroupMemberships.Select(gm => gm.GroupId).ToList(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null)
            return result;

        var bindings = await db.RoleBindings
            .AsNoTracking()
            .Where(b => b.UserId == userId.Value || (b.GroupId != null && user.GroupIds.Contains(b.GroupId.Value)))
            .Select(b => new
            {
                b.ScopeType,
                b.FeedId,
                b.PackagePrefix,
                b.Role.Permissions,
            })
            .ToListAsync(cancellationToken);

        var hasGlobalRead = bindings.Any(b =>
            b.ScopeType == RoleScopeType.Global &&
            b.Permissions.Contains(Permissions.FeedRead, StringComparer.Ordinal));

        if (hasGlobalRead)
        {
            var allFeedIds = await db.Feeds.AsNoTracking().Select(f => f.Id).ToListAsync(cancellationToken);
            foreach (var id in allFeedIds)
                result.Add(id);

            return result;
        }

        foreach (var b in bindings)
        {
            var validFeedScope = b.ScopeType == RoleScopeType.Feed ||
                                 (b.ScopeType == RoleScopeType.PackagePrefix &&
                                  !string.IsNullOrWhiteSpace(b.PackagePrefix));
            if (validFeedScope && b.FeedId.HasValue && b.Permissions.Contains(Permissions.FeedRead, StringComparer.Ordinal))
                result.Add(b.FeedId.Value);
        }

        return result;
    }

    public static bool BindingApplies(
        RoleScopeType scopeType,
        Guid? bindingFeedId,
        string? bindingPrefix,
        Guid? targetFeedId,
        string? targetPackageIdentifier)
    {
        return scopeType switch
        {
            RoleScopeType.Global => true,
            RoleScopeType.Feed => targetFeedId.HasValue && bindingFeedId == targetFeedId,
            RoleScopeType.PackagePrefix =>
                targetFeedId.HasValue &&
                bindingFeedId == targetFeedId &&
                !string.IsNullOrWhiteSpace(targetPackageIdentifier) &&
                MatchesPackagePrefix(targetPackageIdentifier, bindingPrefix),
            _ => false,
        };
    }

    public static bool MatchesPackagePrefix(string packageIdentifier, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(packageIdentifier) || string.IsNullOrWhiteSpace(prefix))
            return false;

        var id = packageIdentifier.Trim();
        var trimmed = prefix.Trim();
        if (trimmed == "*")
            return true;

        if (trimmed.EndsWith('*'))
        {
            var stem = trimmed[..^1];
            return id.StartsWith(stem, StringComparison.OrdinalIgnoreCase);
        }

        if (trimmed.EndsWith('.'))
            return id.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase);

        return string.Equals(id, trimmed, StringComparison.OrdinalIgnoreCase) ||
               id.StartsWith(trimmed + ".", StringComparison.OrdinalIgnoreCase);
    }

    public static bool BindingCoversScope(
        RoleScopeType heldScope,
        Guid? heldFeedId,
        string? heldPrefix,
        RoleScopeType targetScope,
        Guid? targetFeedId,
        string? targetPrefix)
    {
        return heldScope switch
        {
            RoleScopeType.Global => true,
            RoleScopeType.Feed =>
                targetScope is RoleScopeType.Feed or RoleScopeType.PackagePrefix &&
                targetFeedId.HasValue &&
                heldFeedId == targetFeedId,
            RoleScopeType.PackagePrefix =>
                targetScope == RoleScopeType.PackagePrefix &&
                targetFeedId.HasValue &&
                heldFeedId == targetFeedId &&
                PrefixCovers(heldPrefix, targetPrefix),
            _ => false,
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> iff every package identifier matched by <paramref name="targetPrefix"/>
    /// is also matched by <paramref name="heldPrefix"/> (strict subset check preventing prefix escalation).
    /// </summary>
    public static bool PrefixCovers(string? heldPrefix, string? targetPrefix)
    {
        if (string.IsNullOrWhiteSpace(heldPrefix) || string.IsNullOrWhiteSpace(targetPrefix))
            return false;

        var held = heldPrefix.Trim();
        var target = targetPrefix.Trim();

        if (held == "*")
            return true;

        if (target == "*")
            return false;

        if (held.EndsWith('*') || held.EndsWith('.'))
        {
            var heldStem = held.EndsWith('*') ? held[..^1] : held;
            var targetStem = target.EndsWith('*') ? target[..^1] : target;
            return targetStem.StartsWith(heldStem, StringComparison.OrdinalIgnoreCase);
        }

        // Held is an exact namespace "H" (matches "H" and "H.*").
        if (target.EndsWith('*'))
        {
            var targetStem = target[..^1];
            return targetStem.StartsWith(held + ".", StringComparison.OrdinalIgnoreCase);
        }

        if (target.EndsWith('.'))
            return target.StartsWith(held + ".", StringComparison.OrdinalIgnoreCase);

        return string.Equals(target, held, StringComparison.OrdinalIgnoreCase) ||
               target.StartsWith(held + ".", StringComparison.OrdinalIgnoreCase);
    }
}
