using System.ComponentModel.DataAnnotations;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Overlays;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Packages;

public sealed record SaveCorporateOverlayRequest(
    [property: Required] CorporateOverlaySpec Overlay);

public sealed record PreviewCorporateOverlayRequest(
    [property: StringLength(128)] string? Version = null,
    CorporateOverlaySpec? Overlay = null);

public sealed record ReapplyCorporateOverlayRequest(
    [property: Required, StringLength(128, MinimumLength = 1)] string Version);

public sealed class OverlayEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/overlay")
            .WithTags("Overlays");

        group.MapGet("/", GetOverlayAsync)
            .WithName("GetCorporateOverlay")
            .Produces<CorporateOverlayDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapPut("/", SaveOverlayAsync)
            .WithName("SaveCorporateOverlay")
            .Produces<CorporateOverlayDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/", DeleteOverlayAsync)
            .WithName("DeleteCorporateOverlay")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/preview", PreviewOverlayAsync)
            .WithName("PreviewCorporateOverlay")
            .Produces<CorporateOverlayPreviewResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/reapply", ReapplyOverlayAsync)
            .WithName("ReapplyCorporateOverlay")
            .Produces<PackageVersionDetailDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> GetOverlayAsync(
        string feedSlug,
        string packageIdentifier,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CorporateOverlayService overlayService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        // Corporate overlay policies (switches, paths, notes) are never exposed anonymously.
        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.MirrorOverlayManage, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await overlayService.GetAsync(feed, packageIdentifier, ct));
    }

    private static async Task<IResult> SaveOverlayAsync(
        string feedSlug,
        string packageIdentifier,
        SaveCorporateOverlayRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CorporateOverlayService overlayService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.MirrorOverlayManage, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        var saved = await overlayService.SaveAsync(feed, packageIdentifier, request.Overlay, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.overlay_updated",
            "Package",
            $"{feed.Slug}/{saved.PackageIdentifier}",
            new { hasOverlay = saved.Overlay is not null },
            ct: ct);

        return Results.Ok(saved);
    }

    private static async Task<IResult> DeleteOverlayAsync(
        string feedSlug,
        string packageIdentifier,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CorporateOverlayService overlayService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.MirrorOverlayManage, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        await overlayService.DeleteAsync(feed, packageIdentifier, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.overlay_deleted",
            "Package",
            $"{feed.Slug}/{packageIdentifier.Trim()}",
            ct: ct);

        return Results.NoContent();
    }

    private static async Task<IResult> PreviewOverlayAsync(
        string feedSlug,
        string packageIdentifier,
        PreviewCorporateOverlayRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CorporateOverlayService overlayService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.MirrorOverlayManage, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        var effective = await rbac.GetEffectivePermissionsAsync(userId, feed.Id, packageIdentifier, ct);
        var perms = effective?.EffectivePermissions ?? [];
        var includeUnpublished =
            perms.Contains(Permissions.PackageUpload, StringComparer.Ordinal) ||
            perms.Contains(Permissions.PackagePublish, StringComparer.Ordinal) ||
            perms.Contains(Permissions.PackageApprove, StringComparer.Ordinal) ||
            perms.Contains(Permissions.PackageQuarantine, StringComparer.Ordinal) ||
            perms.Contains(Permissions.FeedManage, StringComparer.Ordinal);

        var preview = await overlayService.PreviewAsync(
            feed, packageIdentifier, request.Version, request.Overlay, includeUnpublished, ct);
        return Results.Ok(preview);
    }

    private static async Task<IResult> ReapplyOverlayAsync(
        string feedSlug,
        string packageIdentifier,
        ReapplyCorporateOverlayRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        CorporateOverlayService overlayService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.MirrorOverlayManage, packageIdentifier, ct);
        if (denied is not null)
            return denied;

        // Re-verify package.publish / package.quarantine against the locked row status (prevents TOCTOU).
        var updated = await overlayService.ReapplyToVersionAsync(
            feed,
            packageIdentifier,
            request.Version,
            async (lockedStatus, innerCt) => lockedStatus switch
            {
                PackageVersionStatus.Published => await rbac.HasPermissionAsync(
                    userId, Permissions.PackagePublish, feed.Id, packageIdentifier, innerCt),
                PackageVersionStatus.Quarantined => await rbac.HasPermissionAsync(
                    userId, Permissions.PackageQuarantine, feed.Id, packageIdentifier, innerCt),
                _ => true,
            },
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.overlay_reapplied",
            "PackageVersion",
            $"{feed.Slug}/{updated.PackageIdentifier}@{updated.Version}",
            new { status = updated.Status.ToString() },
            ct: ct);

        return Results.Ok(updated);
    }
}
