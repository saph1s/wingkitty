using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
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
            .RequireFeedTokenCidr()
            .Produces<FeedSummaryDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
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
                request.AllowedCidrs,
                request.IsImmutable,
                request.AllowedAuthenticodeThumbprints),
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext, "feed.created", "Feed", created.Slug,
            new { created.FeedType, created.AuthMode, created.IsImmutable }, ct: ct);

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
            var rawToken = EndpointAuth.TryExtractFeedToken(httpContext);
            if (!string.IsNullOrWhiteSpace(rawToken))
            {
                var tokenService = httpContext.RequestServices.GetRequiredService<FeedTokenService>();
                var validated = await tokenService.ValidateTokenWithDetailsAsync(
                    feed.Id, rawToken, ["feed:push", "feed:promote", "feed:read"], ct);
                if (validated.IsValid)
                    return Results.Ok(feed);
            }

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
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        // Prevent two-step privilege escalation on Virtual feeds: relaxing visibility, auth mode,
        // or CIDR allowlists requires FeedManage on every attached restricted member feed.
        if (feed.FeedType == FeedType.Virtual && IsRelaxingVirtualFeedPolicy(feed, request))
        {
            var virtualFeedService = httpContext.RequestServices.GetRequiredService<VirtualFeedService>();
            var members = await virtualFeedService.GetAttachedMemberFeedsAsync(feed.Id, ct);
            foreach (var member in members.Where(VirtualFeedsEndpoints.IsRestrictedTargetFeed))
            {
                var canManageMember = await rbac.HasPermissionAsync(
                    userId, Permissions.FeedManage, member.Id, null, ct);
                if (!canManageMember)
                {
                    return ApiErrorResults.Forbidden(
                        $"Relaxing access policy on virtual feed '{feed.Slug}' requires '{Permissions.FeedManage}' on attached restricted feed '{member.Slug}'.",
                        httpContext);
                }
            }
        }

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
                request.AllowedCidrs,
                request.IsImmutable,
                request.AllowedAuthenticodeThumbprints),
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext, "feed.updated", "Feed", updated.Slug,
            new
            {
                updated.AuthMode, updated.DeliveryMode, updated.RequireAuthenticode, updated.RequireFourEyesApproval,
                updated.IsImmutable
            }, ct: ct);

        return Results.Ok(updated);
    }

    private static async Task<IResult> DeleteFeedAsync(
        string feedSlug,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CancellationToken ct)
    {
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        await feedService.DeleteFeedAsync(feedSlug, ct);
        await EndpointAuth.RecordAuditAsync(httpContext, "feed.deleted", "Feed", feed.Slug, ct: ct);
        return Results.NoContent();
    }

    private static bool IsRelaxingVirtualFeedPolicy(Feed existing, UpdateFeedRequest request)
    {
        if (!existing.AllowAnonymousCatalog && request.AllowAnonymousCatalog)
            return true;

        if (existing.AuthMode != FeedAuthMode.InternalPublic && request.AuthMode == FeedAuthMode.InternalPublic)
            return true;

        var incomingCidrs = FeedService.ValidateAndNormalizeCidrs(request.AllowedCidrs);
        if (existing.AllowedCidrs.Length == 0)
            return false;

        if (incomingCidrs.Length == 0)
            return true;

        var existingSet = existing.AllowedCidrs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return incomingCidrs.Any(c => !existingSet.Contains(c));
    }
}
