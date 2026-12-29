using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Packages;

public sealed class ApprovalsEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/approvals")
            .WithTags("Approvals");

        group.MapGet("/", ListPendingApprovalsAsync)
            .WithName("ListPendingApprovals")
            .Produces<IReadOnlyList<PendingApprovalItemDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized);

        group.MapGet("/{feedSlug}/{packageIdentifier}/{version}", GetReviewDetailAsync)
            .WithName("GetApprovalReviewDetail")
            .Produces<ApprovalReviewDetailDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ListPendingApprovalsAsync(
        int? limit,
        HttpContext httpContext,
        IRbacService rbac,
        ApprovalsQueryService approvalsService,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var scopes = await rbac.GetApprovalScopesAsync(userId.Value, ct);
        return Results.Ok(await approvalsService.ListPendingApprovalsAsync(scopes, limit ?? 100, ct));
    }

    private static async Task<IResult> GetReviewDetailAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        HttpContext httpContext,
        ApprovalsQueryService approvalsService,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var canReview =
            await rbac.HasPermissionAsync(userId.Value, Permissions.PackageApprove, feed.Id, packageIdentifier, ct) ||
            await rbac.HasPermissionAsync(userId.Value, Permissions.FeedManage, feed.Id, packageIdentifier, ct);
        if (!canReview)
        {
            return ApiErrorResults.Forbidden($"Missing required permission '{Permissions.PackageApprove}'.",
                httpContext);
        }

        var detail = await approvalsService.GetReviewDetailAsync(feed, packageIdentifier, version, ct);
        return detail is null
            ? ApiErrorResults.NotFound($"Package version '{packageIdentifier}@{version}' was not found.", httpContext)
            : Results.Ok(detail);
    }
}
