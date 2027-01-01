using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Packages;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;
using WingKitty.Protocol.Yaml;

namespace WingKitty.Api.Endpoints.Management.Packages;

public sealed class PackageCatalogEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/feeds/{feedSlug}/packages")
            .WithTags("Packages");

        group.MapGet("/", ListPackagesAsync)
            .WithName("ListFeedPackages")
            .Produces<PackageListPageDto>(StatusCodes.Status200OK);

        group.MapPost("/", PublishPackageAsync)
            .WithName("PublishPackageVersion")
            .Produces<PackageVersionDetailDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapPost("/import-yaml", ImportYamlAsync)
            .WithName("ImportWinGetYaml")
            .Produces<PackageVersionDetailDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapGet("/{packageIdentifier}", GetPackageDetailAsync)
            .WithName("GetPackageDetail")
            .Produces<PackageDetailDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapGet("/{packageIdentifier}/versions/{version}", GetVersionDetailAsync)
            .WithName("GetPackageVersionDetail")
            .Produces<PackageVersionDetailDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ListPackagesAsync(
        string feedSlug,
        string? q,
        int? page,
        int? pageSize,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var queryService = httpContext.RequestServices.GetRequiredService<PackageQueryService>();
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

        var allowedPrefixes = access.HasFullFeedRead ? null : access.ReadablePackagePrefixes;
        return Results.Ok(await queryService.ListPackagesForFeedAsync(
            feed,
            access.IncludeUnpublished,
            q,
            page ?? 1,
            pageSize ?? 25,
            allowedPrefixes,
            access.UnpublishedPackagePrefixes,
            ct));
    }

    private static async Task<IResult> GetPackageDetailAsync(
        string feedSlug,
        string packageIdentifier,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        PackageQueryService queryService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (allowed, includeUnpublished, denied) =
            await EndpointAuth.ResolveCatalogReadAccessAsync(httpContext, rbac, feed, packageIdentifier, ct);
        if (!allowed)
            return denied!;

        var detail = await queryService.GetPackageDetailAsync(feed, packageIdentifier, includeUnpublished, ct);
        return detail is null
            ? ApiErrorResults.NotFound($"Package '{packageIdentifier}' was not found in feed '{feedSlug}'.",
                httpContext)
            : Results.Ok(detail);
    }

    private static async Task<IResult> GetVersionDetailAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        HttpContext httpContext,
        PackageQueryService queryService,
        CancellationToken ct)
    {
        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (allowed, includeUnpublished, denied) =
            await EndpointAuth.ResolveCatalogReadAccessAsync(httpContext, rbac, feed, packageIdentifier, ct);
        if (!allowed)
            return denied!;

        var detail =
            await queryService.GetVersionDetailForFeedAsync(feed, packageIdentifier, version, includeUnpublished, ct);
        return detail is null
            ? ApiErrorResults.NotFound($"Package version '{packageIdentifier}@{version}' was not found.", httpContext)
            : Results.Ok(detail);
    }

    private static async Task<IResult> PublishPackageAsync(
        string feedSlug,
        PublishPackageRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        PackagePublishService publishService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var canUpload = await rbac.HasPermissionAsync(userId.Value, Permissions.PackageUpload, feed.Id,
            request.PackageIdentifier, ct);
        var canPublish = await rbac.HasPermissionAsync(userId.Value, Permissions.PackagePublish, feed.Id,
            request.PackageIdentifier, ct);
        if (!canUpload && !canPublish)
        {
            return ApiErrorResults.Forbidden(
                "Missing 'package.upload' or 'package.publish' permission for this package.", httpContext);
        }

        var installers = (request.Installers ?? []).Select(i => new PublishInstallerInput(
            i.Architecture,
            i.InstallerType,
            i.BlobSha256,
            i.ExternalUrl,
            i.InstallerSha256,
            i.Scope,
            i.InstallerLocale,
            i.NestedInstallerType,
            i.NestedInstallerFiles,
            i.ProductCode,
            i.UpgradeCode,
            i.PackageFamilyName,
            i.Switches,
            i.ArpEntries,
            i.ExpectedReturnCodes,
            i.Dependencies,
            i.Commands,
            i.UpgradeBehavior,
            i.ElevationRequirement)).ToArray();

        var created = await publishService.PublishFromCommandAsync(
            feed,
            new PublishPackageVersionCommand(
                request.PackageIdentifier,
                request.PackageVersion,
                request.PackageName,
                request.Publisher,
                request.License,
                request.ShortDescription,
                request.Description,
                request.PackageLocale,
                request.Moniker,
                request.Channel,
                request.PackageUrl,
                request.PublisherUrl,
                request.LicenseUrl,
                request.ReleaseNotes,
                request.Tags,
                installers,
                request.PublishImmediately),
            userId.Value,
            canPublishDirectly: canPublish,
            ct);

        var auditAction = created.Status switch
        {
            PackageVersionStatus.Published => "package.published",
            PackageVersionStatus.PendingApproval => "package.submitted_for_approval",
            _ => "package.draft_created",
        };
        await EndpointAuth.RecordAuditAsync(
            httpContext,
            auditAction,
            "PackageVersion",
            $"{feed.Slug}/{created.PackageIdentifier}@{created.Version}",
            new { status = created.Status.ToString() },
            ct: ct);

        if (created.Status is PackageVersionStatus.Published or PackageVersionStatus.PendingApproval)
        {
            await EndpointAuth.DispatchNotificationAsync(
                httpContext,
                created.Status == PackageVersionStatus.PendingApproval
                    ? NotificationEventTypes.PackagePendingApproval
                    : NotificationEventTypes.PackagePublished,
                $"{created.PackageIdentifier} {created.Version} ({created.Status})",
                $"Published to feed '{feed.Slug}' by {EndpointAuth.GetActorName(httpContext)}.",
                feed.Id,
                new Dictionary<string, string>
                {
                    ["Feed"] = feed.Slug,
                    ["Package"] = created.PackageIdentifier,
                    ["Version"] = created.Version,
                    ["Status"] = created.Status.ToString(),
                },
                ct);
        }

        return Results.Created(
            $"/api/v1/feeds/{feed.Slug}/packages/{Uri.EscapeDataString(created.PackageIdentifier)}/versions/{Uri.EscapeDataString(created.Version)}",
            created);
    }

    private static async Task<IResult> ImportYamlAsync(
        string feedSlug,
        ImportYamlPackageRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        PackagePublishService publishService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var yamlInputs = request.Files
            .Select(f => new YamlManifestFileInput(f.FileName, f.Content))
            .ToArray();

        var preview = WinGetYamlManifestParser.Parse(yamlInputs);
        var canUpload = await rbac.HasPermissionAsync(userId.Value, Permissions.PackageUpload, feed.Id,
            preview.PackageIdentifier, ct);
        var canPublish = await rbac.HasPermissionAsync(userId.Value, Permissions.PackagePublish, feed.Id,
            preview.PackageIdentifier, ct);
        if (!canUpload && !canPublish)
        {
            return ApiErrorResults.Forbidden(
                "Missing 'package.upload' or 'package.publish' permission for this package.", httpContext);
        }

        var created = await publishService.ImportParsedManifestAsync(
            feed,
            preview,
            request.InstallerBlobBindings,
            userId.Value,
            request.PublishImmediately,
            canPublishDirectly: canPublish,
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.yaml_imported",
            "PackageVersion",
            $"{feed.Slug}/{created.PackageIdentifier}@{created.Version}",
            new { status = created.Status.ToString(), fileCount = request.Files.Count },
            ct: ct);

        if (created.Status is PackageVersionStatus.Published or PackageVersionStatus.PendingApproval)
        {
            await EndpointAuth.DispatchNotificationAsync(
                httpContext,
                created.Status == PackageVersionStatus.PendingApproval
                    ? NotificationEventTypes.PackagePendingApproval
                    : NotificationEventTypes.PackagePublished,
                $"{created.PackageIdentifier} {created.Version} imported to {feed.Slug}",
                $"YAML manifest imported by {EndpointAuth.GetActorName(httpContext)}. Status: {created.Status}.",
                feed.Id,
                new Dictionary<string, string>
                {
                    ["Feed"] = feed.Slug,
                    ["Package"] = created.PackageIdentifier,
                    ["Version"] = created.Version,
                    ["Status"] = created.Status.ToString(),
                },
                ct);
        }

        return Results.Created(
            $"/api/v1/feeds/{feed.Slug}/packages/{Uri.EscapeDataString(created.PackageIdentifier)}/versions/{Uri.EscapeDataString(created.Version)}",
            created);
    }
}
