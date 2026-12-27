using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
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
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/{packageIdentifier}/versions/{version}", DeleteVersionAsync)
            .WithName("DeletePackageVersion")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapDelete("/{packageIdentifier}", DeletePackageAsync)
            .WithName("DeletePackage")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> ChangeVersionStatusAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        ChangeVersionStatusRequest request,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var lifecycleService = httpContext.RequestServices.GetRequiredService<PackageLifecycleService>();
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        if (!Enum.IsDefined(request.TargetStatus))
            return ApiErrorResults.BadRequest($"Unknown target status '{request.TargetStatus}'.", httpContext);

        var requiredPermission = request.TargetStatus switch
        {
            PackageVersionStatus.Published => feed.RequireFourEyesApproval
                ? Permissions.PackageApprove
                : Permissions.PackagePublish,
            PackageVersionStatus.Quarantined => Permissions.PackageQuarantine,
            _ => Permissions.PackagePublish,
        };

        var hasAccess = await rbac.HasPermissionAsync(userId.Value, requiredPermission, feed.Id, packageIdentifier, ct);
        if (!hasAccess && request.TargetStatus == PackageVersionStatus.Published)
        {
            hasAccess = await rbac.HasPermissionAsync(
                userId.Value, Permissions.PackageApprove, feed.Id, packageIdentifier, ct);
        }

        if (!hasAccess)
            return ApiErrorResults.Forbidden($"Missing required permission '{requiredPermission}'.", httpContext);

        var canQuarantine = requiredPermission == Permissions.PackageQuarantine ||
                            await rbac.HasPermissionAsync(userId.Value, Permissions.PackageQuarantine, feed.Id,
                                packageIdentifier, ct);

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
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.PackageDelete, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        await lifecycleService.DeletePackageAsync(feed, packageIdentifier, ct);
        return Results.NoContent();
    }
}
