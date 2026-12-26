using WingKitty.Core.Data.Entities;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Infrastructure;

public static class EndpointAuth
{
    public static async Task<(Guid UserId, IResult? Denied)> RequireGlobalPermissionAsync(
        HttpContext httpContext,
        IRbacService rbac,
        string permission,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return (Guid.Empty, ApiErrorResults.Unauthorized(ctx: httpContext));

        if (!await rbac.HasPermissionAsync(userId.Value, permission, null, null, ct))
            return (Guid.Empty, ApiErrorResults.Forbidden($"Missing required permission '{permission}'.", httpContext));

        return (userId.Value, null);
    }

    public static async Task<IResult?> RequireAnyGlobalPermissionAsync(
        HttpContext httpContext,
        IRbacService rbac,
        string[] permissions,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        foreach (var permission in permissions)
        {
            if (await rbac.HasPermissionAsync(userId.Value, permission, null, null, ct))
                return null;
        }

        return ApiErrorResults.Forbidden("Missing required administrative permission.", httpContext);
    }

    public static async Task<(Guid UserId, IResult? Denied)> RequireFeedPermissionAsync(
        HttpContext httpContext,
        IRbacService rbac,
        Feed feed,
        string permission,
        string? packageIdentifier,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return (Guid.Empty, ApiErrorResults.Unauthorized(ctx: httpContext));

        if (!await rbac.HasPermissionAsync(userId.Value, permission, feed.Id, packageIdentifier, ct))
            return (Guid.Empty, ApiErrorResults.Forbidden($"Missing required permission '{permission}'.", httpContext));

        return (userId.Value, null);
    }

    public static async Task<(bool Allowed, bool IncludeUnpublished, IResult? Denied)> ResolveCatalogReadAccessAsync(
        HttpContext httpContext,
        IRbacService rbac,
        Feed feed,
        string? packageIdentifier,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
        {
            return feed.AllowAnonymousCatalog
                ? (true, false, null)
                : (false, false, ApiErrorResults.Unauthorized(ctx: httpContext));
        }

        var effective = await rbac.GetEffectivePermissionsAsync(userId.Value, feed.Id, packageIdentifier, ct);
        var perms = effective?.EffectivePermissions ?? [];

        var canRead = feed.AllowAnonymousCatalog || perms.Contains(Permissions.FeedRead, StringComparer.Ordinal);
        if (!canRead)
        {
            return (false, false,
                ApiErrorResults.Forbidden($"Missing required permission '{Permissions.FeedRead}'.", httpContext));
        }

        var includeUnpublished =
            perms.Contains(Permissions.PackageUpload, StringComparer.Ordinal) ||
            perms.Contains(Permissions.PackagePublish, StringComparer.Ordinal) ||
            perms.Contains(Permissions.PackageApprove, StringComparer.Ordinal) ||
            perms.Contains(Permissions.PackageQuarantine, StringComparer.Ordinal) ||
            perms.Contains(Permissions.FeedManage, StringComparer.Ordinal);

        return (true, includeUnpublished, null);
    }
}
