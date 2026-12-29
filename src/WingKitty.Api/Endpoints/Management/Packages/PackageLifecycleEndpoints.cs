using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Packages;

public sealed class PackageLifecycleEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/feeds/{feedSlug}/packages")
            .WithTags("Packages");

        group.MapPost("/{packageIdentifier}/versions/{version}/status", ChangeVersionStatusAsync)
            .WithName("ChangePackageVersionStatus")
            .Produces<PackageVersionDetailDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/{packageIdentifier}/versions/{version}/reject", RejectVersionAsync)
            .WithName("RejectPackageVersion")
            .Produces<PackageVersionDetailDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapPost("/{packageIdentifier}/versions/{version}/promote", PromoteVersionAsync)
            .WithName("PromotePackageVersion")
            .RequireFeedTokenCidr(ResolvePromotionCidrTargets)
            .Produces<PackageVersionDetailDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/{packageIdentifier}/versions/{version}/pin", SetVersionPinnedAsync)
            .WithName("SetPackageVersionPinned")
            .Produces<PackageVersionDetailDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapDelete("/{packageIdentifier}/versions/{version}", DeleteVersionAsync)
            .WithName("DeletePackageVersion")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/{packageIdentifier}", DeletePackageAsync)
            .WithName("DeletePackage")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> ChangeVersionStatusAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        ChangeVersionStatusRequest request,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        if (!Enum.IsDefined(request.TargetStatus))
            return ApiErrorResults.BadRequest($"Unknown target status '{request.TargetStatus}'.", httpContext);

        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var lifecycleService = httpContext.RequestServices.GetRequiredService<PackageLifecycleService>();

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (canQuarantine, denied) = await AuthorizeStatusChangeAsync(
            httpContext, rbac, feed, packageIdentifier, request.TargetStatus, userId.Value, ct);
        if (denied is not null)
            return denied;

        var queryService = httpContext.RequestServices.GetRequiredService<PackageQueryService>();
        var prior = await queryService.GetVersionDetailAsync(
            feed.Id, packageIdentifier, version, includeUnpublished: true, ct);

        var updated = await lifecycleService.ChangeVersionStatusAsync(
            feed,
            new ChangeVersionStatusCommand(
                packageIdentifier,
                version,
                request.TargetStatus,
                request.Comment,
                userId.Value,
                canQuarantine),
            ct);

        if (prior is null || prior.Status != updated.Status)
            await RecordStatusChangeSideEffectsAsync(httpContext, feed, updated, request, ct);

        return Results.Ok(updated);
    }

    private static async Task<(bool CanQuarantine, IResult? Denied)> AuthorizeStatusChangeAsync(
        HttpContext httpContext,
        IRbacService rbac,
        Feed feed,
        string packageIdentifier,
        PackageVersionStatus targetStatus,
        Guid userId,
        CancellationToken ct)
    {
        var requiredPermission = targetStatus switch
        {
            PackageVersionStatus.Published => feed.RequireFourEyesApproval
                ? Permissions.PackageApprove
                : Permissions.PackagePublish,
            PackageVersionStatus.Quarantined => Permissions.PackageQuarantine,
            PackageVersionStatus.PendingApproval => Permissions.PackageUpload,
            _ => Permissions.PackagePublish,
        };

        var hasAccess = await rbac.HasPermissionAsync(userId, requiredPermission, feed.Id, packageIdentifier, ct);
        if (!hasAccess && targetStatus == PackageVersionStatus.Published && !feed.RequireFourEyesApproval)
        {
            hasAccess = await rbac.HasPermissionAsync(
                userId, Permissions.PackageApprove, feed.Id, packageIdentifier, ct);
        }
        else if (!hasAccess && targetStatus == PackageVersionStatus.PendingApproval)
        {
            hasAccess = await rbac.HasPermissionAsync(
                userId, Permissions.PackagePublish, feed.Id, packageIdentifier, ct);
        }

        if (!hasAccess)
        {
            return (false,
                ApiErrorResults.Forbidden($"Missing required permission '{requiredPermission}'.", httpContext));
        }

        var canQuarantine = requiredPermission == Permissions.PackageQuarantine ||
                            await rbac.HasPermissionAsync(userId, Permissions.PackageQuarantine, feed.Id,
                                packageIdentifier, ct);
        return (canQuarantine, null);
    }

    private static async Task RecordStatusChangeSideEffectsAsync(
        HttpContext httpContext,
        Feed feed,
        PackageVersionDetailDto updated,
        ChangeVersionStatusRequest request,
        CancellationToken ct)
    {
        var action = request.TargetStatus switch
        {
            PackageVersionStatus.Published => "package.approved",
            PackageVersionStatus.Quarantined => "package.quarantined",
            _ => "package.status_changed",
        };
        await EndpointAuth.RecordAuditAsync(
            httpContext,
            action,
            "PackageVersion",
            $"{feed.Slug}/{updated.PackageIdentifier}@{updated.Version}",
            new { status = updated.Status.ToString(), request.Comment },
            ct: ct);

        var notifEvent = request.TargetStatus switch
        {
            PackageVersionStatus.Published => NotificationEventTypes.PackageApproved,
            PackageVersionStatus.Quarantined => NotificationEventTypes.PackageQuarantined,
            PackageVersionStatus.PendingApproval => NotificationEventTypes.PackagePendingApproval,
            _ => null,
        };
        if (notifEvent is null)
            return;

        await EndpointAuth.DispatchNotificationAsync(
            httpContext,
            notifEvent,
            $"{updated.PackageIdentifier} {updated.Version} -> {updated.Status}",
            string.IsNullOrWhiteSpace(request.Comment)
                ? $"Updated in feed '{feed.Slug}' by {EndpointAuth.GetActorName(httpContext)}."
                : $"Updated in feed '{feed.Slug}' by {EndpointAuth.GetActorName(httpContext)}: {request.Comment}",
            feed.Id,
            new Dictionary<string, string>
            {
                ["Feed"] = feed.Slug,
                ["Package"] = updated.PackageIdentifier,
                ["Version"] = updated.Version,
                ["Status"] = updated.Status.ToString(),
            },
            ct);
    }

    private static async Task<IResult> RejectVersionAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        RejectVersionRequest request,
        HttpContext httpContext,
        CancellationToken ct)
    {
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var lifecycleService = httpContext.RequestServices.GetRequiredService<PackageLifecycleService>();

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.PackageApprove, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        var updated = await lifecycleService.RejectVersionAsync(
            feed, packageIdentifier, version, request.Comment, userId, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.rejected",
            "PackageVersion",
            $"{feed.Slug}/{updated.PackageIdentifier}@{updated.Version}",
            new { request.Comment },
            ct: ct);

        await EndpointAuth.DispatchNotificationAsync(
            httpContext,
            NotificationEventTypes.PackageRejected,
            $"{updated.PackageIdentifier} {updated.Version} rejected in {feed.Slug}",
            $"Rejected by {EndpointAuth.GetActorName(httpContext)}: {request.Comment}",
            feed.Id,
            new Dictionary<string, string>
            {
                ["Feed"] = feed.Slug,
                ["Package"] = updated.PackageIdentifier,
                ["Version"] = updated.Version,
            },
            ct);

        return Results.Ok(updated);
    }

    private static async Task<IResult> PromoteVersionAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        PromotePackageRequest request,
        HttpContext httpContext,
        CancellationToken ct)
    {
        if (!httpContext.User.GetUserId().HasValue &&
            string.IsNullOrWhiteSpace(EndpointAuth.TryExtractFeedToken(httpContext)))
        {
            return ApiErrorResults.Unauthorized(ctx: httpContext);
        }

        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var promotionService = httpContext.RequestServices.GetRequiredService<PackagePromotionService>();

        var sourceFeed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (sourceFeed is null)
            return ApiErrorResults.NotFound($"Source feed '{feedSlug}' was not found.", httpContext);

        var targetFeed = await feedService.FindBySlugAsync(request.TargetFeedSlug, ct);
        if (targetFeed is null)
            return ApiErrorResults.NotFound($"Target feed '{request.TargetFeedSlug}' was not found.", httpContext);

        var (actor, denied) = await AuthorizePromotionAsync(
            httpContext, sourceFeed, targetFeed, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        var promoted = await promotionService.PromoteVersionAsync(
            sourceFeed,
            targetFeed,
            new PromoteVersionCommand(
                packageIdentifier, version, request.Comment, actor!.UserId, actor.CanPublishDirectly),
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.promoted",
            "PackageVersion",
            $"{targetFeed.Slug}/{promoted.PackageIdentifier}@{promoted.Version}",
            new
            {
                fromFeed = sourceFeed.Slug, toFeed = targetFeed.Slug, status = promoted.Status.ToString(),
                request.Comment
            },
            actorNameOverride: actor.ActorName,
            ct: ct);

        var promotionMetadata = new Dictionary<string, string>
        {
            ["SourceFeed"] = sourceFeed.Slug,
            ["TargetFeed"] = targetFeed.Slug,
            ["Package"] = promoted.PackageIdentifier,
            ["Version"] = promoted.Version,
            ["Status"] = promoted.Status.ToString(),
        };

        await EndpointAuth.DispatchNotificationAsync(
            httpContext,
            NotificationEventTypes.PackagePromoted,
            $"{promoted.PackageIdentifier} {promoted.Version} promoted: {sourceFeed.Slug} -> {targetFeed.Slug}",
            $"Promoted by {actor.ActorName}. Target status: {promoted.Status}.",
            targetFeed.Id,
            promotionMetadata,
            ct);

        if (promoted.Status == PackageVersionStatus.PendingApproval)
        {
            await EndpointAuth.DispatchNotificationAsync(
                httpContext,
                NotificationEventTypes.PackagePendingApproval,
                $"{promoted.PackageIdentifier} {promoted.Version} awaiting approval in {targetFeed.Slug}",
                $"Promoted from '{sourceFeed.Slug}' by {actor.ActorName} and requires review before publishing.",
                targetFeed.Id,
                promotionMetadata,
                ct);
        }

        return Results.Created(
            $"/api/v1/feeds/{targetFeed.Slug}/packages/{Uri.EscapeDataString(promoted.PackageIdentifier)}/versions/{Uri.EscapeDataString(promoted.Version)}",
            promoted);
    }

    private static async Task<(FeedActionActor? Actor, IResult? Denied)> AuthorizePromotionAsync(
        HttpContext httpContext,
        Feed sourceFeed,
        Feed targetFeed,
        string packageIdentifier,
        CancellationToken ct)
    {
        var sessionUserId = httpContext.User.GetUserId();
        return sessionUserId.HasValue
            ? await AuthorizeSessionPromotionAsync(
                httpContext, sessionUserId.Value, sourceFeed, targetFeed, packageIdentifier, ct)
            : await AuthorizeTokenPromotionAsync(httpContext, sourceFeed, targetFeed, ct);
    }

    private static async Task<(FeedActionActor? Actor, IResult? Denied)> AuthorizeSessionPromotionAsync(
        HttpContext httpContext,
        Guid sessionUserId,
        Feed sourceFeed,
        Feed targetFeed,
        string packageIdentifier,
        CancellationToken ct)
    {
        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var canReadSource = sourceFeed.AllowAnonymousCatalog ||
                            await rbac.HasPermissionAsync(
                                sessionUserId, Permissions.FeedRead, sourceFeed.Id, packageIdentifier, ct);
        var canPromoteTarget = await rbac.HasPermissionAsync(
            sessionUserId, Permissions.PackagePromote, targetFeed.Id, packageIdentifier, ct);

        if (!canReadSource || !canPromoteTarget)
        {
            return (null, ApiErrorResults.Forbidden(
                "Promotion requires 'feed.read' on the source feed and 'package.promote' on the target feed.",
                httpContext));
        }

        var canPublishDirectly = await rbac.HasPermissionAsync(
            sessionUserId, Permissions.PackagePublish, targetFeed.Id, packageIdentifier, ct);
        return (new FeedActionActor(
            sessionUserId, EndpointAuth.GetActorName(httpContext), false, canPublishDirectly), null);
    }

    private static IEnumerable<FeedCidrTarget> ResolvePromotionCidrTargets(EndpointFilterInvocationContext context)
    {
        var targetSlug = context.Arguments.OfType<PromotePackageRequest>().FirstOrDefault()?.TargetFeedSlug;
        var sourceSlug = context.HttpContext.GetRouteValue("feedSlug")?.ToString();

        if (!string.IsNullOrWhiteSpace(targetSlug))
        {
            yield return FeedCidrTarget.BySlug(targetSlug,
                "Client IP address is not in the target feed's allowed CIDR list.");
        }

        if (!string.IsNullOrWhiteSpace(sourceSlug))
        {
            yield return FeedCidrTarget.BySlug(sourceSlug,
                "Client IP address is not in the source feed's allowed CIDR list.");
        }
    }

    private static async Task<(FeedActionActor? Actor, IResult? Denied)> AuthorizeTokenPromotionAsync(
        HttpContext httpContext,
        Feed sourceFeed,
        Feed targetFeed,
        CancellationToken ct)
    {
        var targetToken = EndpointAuth.TryExtractFeedToken(httpContext);
        if (string.IsNullOrWhiteSpace(targetToken))
            return (null, ApiErrorResults.Unauthorized(ctx: httpContext));

        var tokenService = httpContext.RequestServices.GetRequiredService<FeedTokenService>();
        var validatedTarget = await tokenService.ValidateTokenWithDetailsAsync(
            targetFeed.Id, targetToken, ["feed:promote"], ct);
        if (!validatedTarget.IsValid)
        {
            return (null, ApiErrorResults.Unauthorized(
                "Invalid or insufficiently scoped target feed token (requires 'feed:promote').",
                httpContext));
        }

        if (!sourceFeed.AllowAnonymousCatalog && sourceFeed.AuthMode != FeedAuthMode.InternalPublic)
        {
            var sourceToken = httpContext.Request.Headers["X-WingKitty-Source-Token"].FirstOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(sourceToken) ||
                !await tokenService.ValidateTokenAsync(sourceFeed.Id, sourceToken, "feed:read", ct))
            {
                return (null, ApiErrorResults.Unauthorized(
                    "Source feed is private; provide a 'feed:read' source token via X-WingKitty-Source-Token.",
                    httpContext));
            }
        }

        var prefix = validatedTarget.Prefix ?? targetToken[..Math.Min(12, targetToken.Length)];
        return (new FeedActionActor(null, $"token:{prefix}", true, !targetFeed.RequireFourEyesApproval), null);
    }

    private static async Task<IResult> SetVersionPinnedAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        SetVersionPinnedRequest request,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var lifecycleService = httpContext.RequestServices.GetRequiredService<PackageLifecycleService>();

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var canPin =
            await rbac.HasPermissionAsync(userId.Value, Permissions.PackagePublish, feed.Id, packageIdentifier, ct) ||
            await rbac.HasPermissionAsync(userId.Value, Permissions.FeedManage, feed.Id, packageIdentifier, ct);
        if (!canPin)
            return ApiErrorResults.Forbidden("Missing 'package.publish' or 'feed.manage' permission.", httpContext);

        var updated = await lifecycleService.SetVersionPinnedAsync(
            feed, packageIdentifier, version, request.IsPinned, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            request.IsPinned ? "package.pinned" : "package.unpinned",
            "PackageVersion",
            $"{feed.Slug}/{updated.PackageIdentifier}@{updated.Version}",
            ct: ct);

        return Results.Ok(updated);
    }

    private static async Task<IResult> DeleteVersionAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        HttpContext httpContext,
        PackageLifecycleService lifecycleService,
        CancellationToken ct)
    {
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.PackageDelete, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        await lifecycleService.DeleteVersionAsync(feed, packageIdentifier, version, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.version_deleted",
            "PackageVersion",
            $"{feed.Slug}/{packageIdentifier}@{version}",
            ct: ct);

        await EndpointAuth.DispatchNotificationAsync(
            httpContext,
            NotificationEventTypes.PackageDeleted,
            $"{packageIdentifier} {version} deleted from {feed.Slug}",
            $"Version {version} deleted by {EndpointAuth.GetActorName(httpContext)}.",
            feed.Id,
            new Dictionary<string, string>
            {
                ["Feed"] = feed.Slug,
                ["Package"] = packageIdentifier,
                ["Version"] = version,
            },
            ct);

        return Results.NoContent();
    }

    private static async Task<IResult> DeletePackageAsync(
        string feedSlug,
        string packageIdentifier,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        PackageLifecycleService lifecycleService,
        CancellationToken ct)
    {
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.PackageDelete, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        await lifecycleService.DeletePackageAsync(feed, packageIdentifier, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.deleted",
            "Package",
            $"{feed.Slug}/{packageIdentifier}",
            ct: ct);

        await EndpointAuth.DispatchNotificationAsync(
            httpContext,
            NotificationEventTypes.PackageDeleted,
            $"{packageIdentifier} deleted from {feed.Slug}",
            $"Package deleted by {EndpointAuth.GetActorName(httpContext)}.",
            feed.Id,
            new Dictionary<string, string>
            {
                ["Feed"] = feed.Slug,
                ["Package"] = packageIdentifier,
            },
            ct);

        return Results.NoContent();
    }
}
