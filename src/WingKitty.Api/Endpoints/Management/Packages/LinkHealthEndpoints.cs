using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.LinkHealth;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Packages;

public sealed record CheckLinksRequest(
    bool? VerifyHash = null,
    [property: Range(1, 200)] int? BatchSize = null);

public sealed class LinkHealthEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/feeds/{feedSlug}/link-health", GetFeedSummaryAsync)
            .WithTags("LinkHealth")
            .WithName("GetFeedLinkHealthSummary")
            .Produces<LinkHealthFeedSummaryDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        app.MapPost(
                "/api/v1/feeds/{feedSlug}/packages/{packageIdentifier}/versions/{version}/check-links",
                CheckVersionLinksAsync)
            .WithTags("LinkHealth")
            .WithName("CheckPackageVersionLinks")
            .RequireRateLimiting("link-health")
            .Produces<LinkHealthCheckSummaryDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorResponse>(StatusCodes.Status429TooManyRequests);

        app.MapPost("/api/v1/link-health/check", TriggerBatchCheckAsync)
            .WithTags("LinkHealth")
            .WithName("TriggerLinkHealthCheck")
            .RequireRateLimiting("link-health")
            .Produces<LinkHealthCheckSummaryDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorResponse>(StatusCodes.Status429TooManyRequests);
    }

    private static async Task<IResult> GetFeedSummaryAsync(
        string feedSlug,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        LinkHealthMonitorService monitorService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (allowed, includeUnpublished, denied) =
            await EndpointAuth.ResolveCatalogReadAccessAsync(httpContext, rbac, feed, null, ct);
        if (!allowed)
            return denied!;

        return Results.Ok(await monitorService.GetFeedSummaryAsync(feed, includeUnpublished, ct));
    }

    private static async Task<IResult> CheckVersionLinksAsync(
        string feedSlug,
        string packageIdentifier,
        string version,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        LinkHealthMonitorService monitorService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var canQuarantine = await rbac.HasPermissionAsync(
            userId.Value, Permissions.PackageQuarantine, feed.Id, packageIdentifier, ct);
        var canManage = await rbac.HasPermissionAsync(userId.Value, Permissions.FeedManage, feed.Id, null, ct);
        if (!canQuarantine && !canManage)
        {
            return ApiErrorResults.Forbidden(
                "Missing 'package.quarantine' or 'feed.manage' permission to run link health checks.", httpContext);
        }

        var (request, parseError) = await ReadOptionalRequestAsync(httpContext, ct);
        if (parseError is not null)
            return parseError;

        var result = await monitorService.CheckPackageVersionAsync(
            feed, packageIdentifier, version, request?.VerifyHash, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "link_health.version_checked",
            "PackageVersion",
            $"{feed.Slug}/{packageIdentifier.Trim()}@{version.Trim()}",
            new
            {
                verifyHash = request?.VerifyHash,
                checkedCount = result.CheckedCount,
                healthyCount = result.HealthyCount,
                brokenCount = result.BrokenCount,
                hashDriftCount = result.HashDriftCount,
                autoQuarantinedCount = result.AutoQuarantinedCount,
            },
            ct: ct);

        return Results.Ok(result);
    }

    private static async Task<IResult> TriggerBatchCheckAsync(
        HttpContext httpContext,
        IRbacService rbac,
        LinkHealthMonitorService monitorService,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemSettingsManage, ct);
        if (denied is not null)
            return denied;

        var (request, parseError) = await ReadOptionalRequestAsync(httpContext, ct);
        if (parseError is not null)
            return parseError;

        var result = await monitorService.CheckDueInstallersAsync(
            request?.BatchSize, request?.VerifyHash, throwIfDisabled: true, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "link_health.batch_checked",
            "System",
            "link-health",
            new
            {
                batchSize = request?.BatchSize,
                verifyHash = request?.VerifyHash,
                checkedCount = result.CheckedCount,
                healthyCount = result.HealthyCount,
                brokenCount = result.BrokenCount,
                hashDriftCount = result.HashDriftCount,
                autoQuarantinedCount = result.AutoQuarantinedCount,
            },
            ct: ct);

        return Results.Ok(result);
    }

    private static async Task<(CheckLinksRequest? Request, IResult? Error)> ReadOptionalRequestAsync(
        HttpContext httpContext,
        CancellationToken ct)
    {
        if (httpContext.Request.ContentLength == 0)
            return (null, null);

        using var reader = new StreamReader(httpContext.Request.Body, leaveOpen: true);
        var raw = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);

        var jsonOptions = httpContext.RequestServices
            .GetRequiredService<IOptions<JsonOptions>>()
            .Value.SerializerOptions;

        CheckLinksRequest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<CheckLinksRequest>(raw, jsonOptions);
        }
        catch (JsonException)
        {
            return (null, ApiErrorResults.BadRequest("Malformed JSON request body.", httpContext));
        }

        if (parsed?.BatchSize is < 1 or > 200)
            return (null, ApiErrorResults.BadRequest("BatchSize must be between 1 and 200.", httpContext));

        return (parsed, null);
    }
}
