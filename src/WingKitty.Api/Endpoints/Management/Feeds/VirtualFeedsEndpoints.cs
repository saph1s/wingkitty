using System.ComponentModel.DataAnnotations;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Feeds;

public sealed record SetVirtualFeedMembersRequest(
    [property: Required, MaxLength(64)] IReadOnlyList<string> TargetFeedSlugs);

public sealed class VirtualFeedsEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/feeds")
            .WithTags("Feeds");

        group.MapGet("/topology", GetTopologyAsync)
            .WithName("GetFeedTopology")
            .Produces<FeedTopologyDto>(StatusCodes.Status200OK);

        group.MapGet("/{feedSlug}/members", GetMembersAsync)
            .WithName("GetVirtualFeedMembers")
            .Produces<IReadOnlyList<VirtualFeedMemberDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPut("/{feedSlug}/members", SetMembersAsync)
            .WithName("SetVirtualFeedMembers")
            .Produces<IReadOnlyList<VirtualFeedMemberDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> GetTopologyAsync(
        HttpContext httpContext,
        IRbacService rbac,
        VirtualFeedService virtualFeedService,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        var readableIds = await rbac.GetReadableFeedIdsAsync(userId, ct);
        return Results.Ok(await virtualFeedService.GetTopologyAsync(readableIds, ct));
    }

    private static async Task<IResult> GetMembersAsync(
        string feedSlug,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        VirtualFeedService virtualFeedService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var userId = httpContext.User.GetUserId();
        var access = await rbac.GetFeedCatalogAccessAsync(userId, feed.Id, feed.AllowAnonymousCatalog, ct);
        if (!access.Allowed)
        {
            return userId.HasValue
                ? ApiErrorResults.Forbidden($"Missing required permission '{Permissions.FeedRead}'.", httpContext)
                : ApiErrorResults.Unauthorized(ctx: httpContext);
        }

        var readableIds = await rbac.GetReadableFeedIdsAsync(userId, ct);
        return Results.Ok(await virtualFeedService.GetMembersAsync(feed.Slug, readableIds, ct));
    }

    private static async Task<IResult> SetMembersAsync(
        string feedSlug,
        SetVirtualFeedMembersRequest request,
        HttpContext httpContext,
        FeedService feedService,
        VirtualFeedService virtualFeedService,
        CancellationToken ct)
    {
        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        // Prevent cross-feed privilege escalation: caller must have FeedRead on every target feed,
        // and FeedManage on any restricted target feed (non-anonymous, non-public auth, or CIDR-restricted)
        // to avoid two-step visibility escalation or token/CIDR boundary bypasses via the Virtual feed.
        var targetFeeds = await virtualFeedService.ResolveTargetFeedsAsync(request.TargetFeedSlugs, ct);

        foreach (var target in targetFeeds)
        {
            var canReadTarget = target.AllowAnonymousCatalog ||
                                await rbac.HasPermissionAsync(userId.Value, Permissions.FeedRead, target.Id, null, ct);
            if (!canReadTarget)
            {
                return ApiErrorResults.Forbidden(
                    $"Missing required permission '{Permissions.FeedRead}' on target feed '{target.Slug}'.",
                    httpContext);
            }

            if (IsRestrictedTargetFeed(target))
            {
                var canManageTarget = await rbac.HasPermissionAsync(
                    userId.Value, Permissions.FeedManage, target.Id, null, ct);
                if (!canManageTarget)
                {
                    return ApiErrorResults.Forbidden(
                        $"Attaching restricted feed '{target.Slug}' to virtual feed '{feed.Slug}' requires '{Permissions.FeedManage}' on '{target.Slug}'.",
                        httpContext);
                }
            }
        }

        var updated = await virtualFeedService.SetMembersAsync(feed.Slug, request.TargetFeedSlugs, ct);
        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "feed.virtual_members_updated",
            "Feed",
            feed.Slug,
            new { members = updated.Select(m => m.TargetFeedSlug).ToArray() },
            ct: ct);

        return Results.Ok(updated);
    }

    internal static bool IsRestrictedTargetFeed(Feed target) =>
        !target.AllowAnonymousCatalog ||
        target.AuthMode != FeedAuthMode.InternalPublic ||
        target.AllowedCidrs.Length > 0;
}
