using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Options;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Upstream;

public sealed record MirrorImportRequest(
    [property: Required, StringLength(128, MinimumLength = 1)] string PackageIdentifier,
    [property: StringLength(128)] string? Version = null,
    bool? RehostBinaries = null,
    bool PublishImmediately = true);

public sealed class UpstreamEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var upstream = app.MapGroup("/api/v1/upstream")
            .WithTags("Upstream");

        upstream.MapGet("/status", GetStatusAsync)
            .WithName("GetUpstreamSyncStatus")
            .Produces<UpstreamSyncStatusDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        upstream.MapGet("/search", SearchAsync)
            .WithName("SearchUpstreamCatalog")
            .Produces<UpstreamPackagePageDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        upstream.MapGet("/packages/{packageIdentifier}", GetPackageAsync)
            .WithName("GetUpstreamPackage")
            .Produces<UpstreamPackageDetailDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        upstream.MapPost("/sync", SyncNowAsync)
            .WithName("SyncUpstreamCatalog")
            .Produces<UpstreamSyncResultDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        app.MapPost("/api/v1/feeds/{feedSlug}/mirror/import", ImportToFeedAsync)
            .WithTags("Upstream")
            .WithName("ImportUpstreamPackage")
            .Produces<MirrorImportResultDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> GetStatusAsync(
        HttpContext httpContext,
        IRbacService rbac,
        UpstreamSyncService syncService,
        CancellationToken ct)
    {
        var denied = await RequireUpstreamBrowsePermissionAsync(httpContext, rbac, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await syncService.GetSyncStatusAsync(ct));
    }

    private static async Task<IResult> SearchAsync(
        string? q,
        int? page,
        int? pageSize,
        HttpContext httpContext,
        IRbacService rbac,
        UpstreamSyncService syncService,
        CancellationToken ct)
    {
        var denied = await RequireUpstreamBrowsePermissionAsync(httpContext, rbac, ct);
        if (denied is not null)
            return denied;

        if (q is { Length: > 128 })
            return ApiErrorResults.BadRequest("Search query 'q' must not exceed 128 characters.", httpContext);

        return Results.Ok(await syncService.SearchAsync(q, page ?? 1, pageSize ?? 25, ct));
    }

    private static async Task<IResult> GetPackageAsync(
        string packageIdentifier,
        HttpContext httpContext,
        IRbacService rbac,
        UpstreamSyncService syncService,
        CancellationToken ct)
    {
        var denied = await RequireUpstreamBrowsePermissionAsync(httpContext, rbac, ct);
        if (denied is not null)
            return denied;

        var detail = await syncService.GetPackageAsync(packageIdentifier, ct);
        return detail is null
            ? ApiErrorResults.NotFound($"Upstream package '{packageIdentifier}' was not found.", httpContext)
            : Results.Ok(detail);
    }

    private static async Task<IResult> SyncNowAsync(
        bool? force,
        HttpContext httpContext,
        IRbacService rbac,
        UpstreamSyncService syncService,
        IOptions<WingKittyOptions> optionsAccessor,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemSettingsManage, ct);
        if (denied is not null)
            return denied;

        var result = await syncService.SyncIndexAsync(force ?? false, ct);
        var sourceName = UpstreamSyncService.NormalizeSourceName(optionsAccessor.Value.Upstream.SourceName);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "upstream.index_synced",
            "UpstreamSource",
            sourceName,
            new { result.SkippedNotModified, result.PackageCount },
            ct: ct);

        return Results.Ok(result);
    }

    private static async Task<IResult> ImportToFeedAsync(
        string feedSlug,
        MirrorImportRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        UpstreamMirrorService mirrorService,
        CancellationToken ct)
    {
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var packageId = request.PackageIdentifier.Trim();
        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.MirrorImport, packageId, ct);
        if (denied is not null)
            return denied;

        var canPublish = await rbac.HasPermissionAsync(
            userId, Permissions.PackagePublish, feed.Id, packageId, ct);

        var result = await mirrorService.ImportAsync(
            feed,
            new MirrorImportCommand(
                packageId,
                request.Version?.Trim(),
                request.RehostBinaries,
                request.PublishImmediately),
            userId,
            canPublishDirectly: canPublish,
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "mirror.package_imported",
            "PackageVersion",
            $"{feed.Slug}/{result.Version.PackageIdentifier}@{result.Version.Version}",
            new
            {
                result.UpstreamKind,
                result.RehostedInstallerCount,
                result.ExternalInstallerCount,
                status = result.Version.Status.ToString(),
            },
            ct: ct);

        if (result.Version.Status is PackageVersionStatus.Published or PackageVersionStatus.PendingApproval)
        {
            await EndpointAuth.DispatchNotificationAsync(
                httpContext,
                result.Version.Status == PackageVersionStatus.PendingApproval
                    ? NotificationEventTypes.PackagePendingApproval
                    : NotificationEventTypes.PackagePublished,
                $"{result.Version.PackageIdentifier} {result.Version.Version} mirrored to {feed.Slug}",
                $"Imported from winget-pkgs by {EndpointAuth.GetActorName(httpContext)} ({result.RehostedInstallerCount} re-hosted, {result.ExternalInstallerCount} external).",
                feed.Id,
                new Dictionary<string, string>
                {
                    ["Feed"] = feed.Slug,
                    ["Package"] = result.Version.PackageIdentifier,
                    ["Version"] = result.Version.Version,
                    ["Status"] = result.Version.Status.ToString(),
                },
                ct);
        }

        return Results.Created(
            $"/api/v1/feeds/{feed.Slug}/packages/{Uri.EscapeDataString(result.Version.PackageIdentifier)}/versions/{Uri.EscapeDataString(result.Version.Version)}",
            result);
    }

    private static async Task<IResult?> RequireUpstreamBrowsePermissionAsync(
        HttpContext httpContext,
        IRbacService rbac,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        // MirrorImport is a feed-scoped permission: allow users who hold it on any feed/prefix.
        if (await rbac.HasPermissionAnywhereAsync(userId.Value, Permissions.MirrorImport, ct) ||
            await rbac.HasPermissionAsync(userId.Value, Permissions.SystemSettingsManage, null, null, ct) ||
            await rbac.HasPermissionAsync(userId.Value, Permissions.SystemFeedsCreate, null, null, ct))
        {
            return null;
        }

        return ApiErrorResults.Forbidden("Missing required permission to browse the upstream catalog.", httpContext);
    }
}
