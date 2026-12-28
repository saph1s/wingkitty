using System.Security.Claims;
using WingKitty.Api.Middleware;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Features.Audit;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Notifications;
using WingKitty.Core.Security;

namespace WingKitty.Api.Infrastructure;

public sealed record FeedActionActor(
    Guid? UserId,
    string ActorName,
    bool IsFeedToken,
    bool CanPublishDirectly);

public static class EndpointAuth
{
    public static string? TryExtractFeedToken(HttpContext httpContext)
    {
        var customHeader = httpContext.Request.Headers["X-WingKitty-Token"].FirstOrDefault()?.Trim();
        if (!string.IsNullOrWhiteSpace(customHeader))
            return customHeader;

        var auth = httpContext.Request.Headers.Authorization.FirstOrDefault()?.Trim();
        if (!string.IsNullOrWhiteSpace(auth) &&
            auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = auth[7..].Trim();
            if (!string.IsNullOrWhiteSpace(token))
                return token;
        }

        return null;
    }

    public static async Task<(FeedActionActor? Actor, IResult? Denied)> RequireFeedPushAccessAsync(
        HttpContext httpContext,
        Feed feed,
        string? packageIdentifier,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (userId.HasValue)
        {
            var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
            var canUpload = string.IsNullOrWhiteSpace(packageIdentifier)
                ? await rbac.HasAnyFeedScopePermissionAsync(userId.Value, Permissions.PackageUpload, feed.Id, ct)
                : await rbac.HasPermissionAsync(userId.Value, Permissions.PackageUpload, feed.Id, packageIdentifier,
                    ct);
            var canPublish = string.IsNullOrWhiteSpace(packageIdentifier)
                ? await rbac.HasAnyFeedScopePermissionAsync(userId.Value, Permissions.PackagePublish, feed.Id, ct)
                : await rbac.HasPermissionAsync(userId.Value, Permissions.PackagePublish, feed.Id, packageIdentifier,
                    ct);

            if (!canUpload && !canPublish)
            {
                return (null, ApiErrorResults.Forbidden(
                    "Missing 'package.upload' or 'package.publish' permission for this feed.", httpContext));
            }

            return (new FeedActionActor(
                userId.Value,
                GetActorName(httpContext),
                IsFeedToken: false,
                CanPublishDirectly: canPublish), null);
        }

        var rawToken = TryExtractFeedToken(httpContext);
        if (!string.IsNullOrWhiteSpace(rawToken))
        {
            if (feed.AllowedCidrs.Length > 0 &&
                !WinGetAuthMiddleware.IsIpAllowed(
                    httpContext.Connection.RemoteIpAddress, feed.AllowedCidrs))
            {
                return (null, ApiErrorResults.Forbidden(
                    "Client IP address is not in the feed's allowed CIDR list.", httpContext));
            }

            var tokenService = httpContext.RequestServices.GetRequiredService<FeedTokenService>();
            var validated = await tokenService.ValidateTokenWithDetailsAsync(feed.Id, rawToken, ["feed:push"], ct);
            if (validated.IsValid)
            {
                var prefix = validated.Prefix ?? rawToken[..Math.Min(12, rawToken.Length)];
                return (new FeedActionActor(
                    UserId: null,
                    ActorName: $"token:{prefix}",
                    IsFeedToken: true,
                    CanPublishDirectly: !feed.RequireFourEyesApproval), null);
            }

            return (null,
                ApiErrorResults.Unauthorized("Invalid or insufficiently scoped feed token (requires 'feed:push').",
                    httpContext));
        }

        return (null, ApiErrorResults.Unauthorized(ctx: httpContext));
    }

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

    public static string GetActorName(HttpContext httpContext) =>
        httpContext.User.FindFirstValue(ClaimTypes.Name)
        ?? httpContext.User.FindFirstValue("preferred_username")
        ?? httpContext.User.GetUserId()?.ToString("D")
        ?? "anonymous";

    public static async Task RecordAuditAsync(
        HttpContext httpContext,
        string action,
        string resourceType,
        string resourceId,
        object? details = null,
        string? actorNameOverride = null,
        CancellationToken ct = default)
    {
        var audit = httpContext.RequestServices.GetRequiredService<AuditService>();
        var ip = httpContext.Connection.RemoteIpAddress?.ToString();
        await audit.RecordAsync(
            new AuditRecordRequest(
                httpContext.User.GetUserId(),
                actorNameOverride ?? GetActorName(httpContext),
                action,
                resourceType,
                resourceId,
                details,
                ip),
            ct);
    }

    public static Task DispatchNotificationAsync(
        HttpContext httpContext,
        string eventType,
        string title,
        string message,
        Guid? feedId = null,
        Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
    {
        var timeProvider = httpContext.RequestServices.GetRequiredService<TimeProvider>();
        var evt = new NotificationEvent(eventType, title, message, timeProvider.GetUtcNow(), metadata);

        // Enqueue onto the non-blocking background worker so slow or unreachable webhooks never stall HTTP responses.
        var queue = httpContext.RequestServices.GetService<NotificationDispatchChannel>();
        if (queue is not null)
        {
            queue.Enqueue(evt, feedId);
            return Task.CompletedTask;
        }

        var dispatcher = httpContext.RequestServices.GetRequiredService<NotificationDispatcher>();
        return dispatcher.DispatchAsync(evt, feedId, ct);
    }
}
