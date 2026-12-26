using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Feeds;

public sealed class FeedsEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/feeds")
            .WithTags("Feeds");

        group.MapGet("/", ListFeedsAsync)
            .WithName("ListFeeds")
            .Produces<IReadOnlyList<FeedSummaryDto>>(StatusCodes.Status200OK);

        group.MapPost("/", CreateFeedAsync)
            .WithName("CreateFeed")
            .Produces<FeedSummaryDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapGet("/{feedSlug}", GetFeedAsync)
            .WithName("GetFeed")
            .Produces<FeedSummaryDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPut("/{feedSlug}", UpdateFeedAsync)
            .WithName("UpdateFeed")
            .Produces<FeedSummaryDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapDelete("/{feedSlug}", DeleteFeedAsync)
            .WithName("DeleteFeed")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> ListFeedsAsync(
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        var readableIds = await rbac.GetReadableFeedIdsAsync(userId, ct);
        return Results.Ok(await feedService.ListFeedsAsync(readableIds, ct));
    }

    private static async Task<IResult> CreateFeedAsync(
        CreateFeedRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemFeedsCreate, ct);
        if (denied is not null)
            return denied;

        var created = await feedService.CreateFeedAsync(
            new CreateFeedCommand(
                request.Slug,
                request.DisplayName,
                request.Description,
                request.FeedType,
                request.AuthMode,
                request.DeliveryMode,
                request.AllowAnonymousCatalog,
                request.RequireAuthenticode,
                request.RequireFourEyesApproval,
                request.AllowedCidrs),
            ct);

        return Results.Created($"/api/v1/feeds/{created.Slug}", created);
    }

    private static async Task<IResult> GetFeedAsync(
        string feedSlug,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CancellationToken ct)
    {
        var feed = await feedService.GetSummaryBySlugAsync(feedSlug, ct);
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

        return Results.Ok(feed);
    }

    private static async Task<IResult> UpdateFeedAsync(
        string feedSlug,
        UpdateFeedRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        var updated = await feedService.UpdateFeedAsync(
            feedSlug,
            new UpdateFeedCommand(
                request.DisplayName,
                request.Description,
                request.AuthMode,
                request.DeliveryMode,
                request.AllowAnonymousCatalog,
                request.RequireAuthenticode,
                request.RequireFourEyesApproval,
                request.AllowedCidrs),
            ct);

        return Results.Ok(updated);
    }

    private static async Task<IResult> DeleteFeedAsync(
        string feedSlug,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        await feedService.DeleteFeedAsync(feedSlug, ct);
        return Results.NoContent();
    }
}
