using System.ComponentModel.DataAnnotations;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Features.Watchers;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Watchers;

public sealed record SaveWatcherRequest(
    [property: Required, StringLength(128, MinimumLength = 1)] string PackageIdentifier,
    UpstreamKind Provider,
    [property: Required, StringLength(1024, MinimumLength = 1)] string SourceUrl,
    [property: StringLength(512)] string? AssetRegex = null,
    [property: StringLength(512)] string? SecretToken = null,
    bool ClearSecret = false,
    [property: Required, StringLength(128, MinimumLength = 1)] string CronExpression = "0 0 */6 * * ?",
    bool AutoPublish = false,
    bool Enabled = true);

public sealed record TestWatcherRegexRequest(
    UpstreamKind Provider,
    [property: Required, StringLength(1024, MinimumLength = 1)] string SourceUrl,
    [property: StringLength(512)] string? AssetRegex = null,
    [property: StringLength(512)] string? SecretToken = null,
    [property: StringLength(64)] string? FeedSlug = null,
    Guid? WatcherId = null,
    [property: Range(1, 15)] int MaxReleases = 5);

public sealed record RunWatcherRequest(bool Force = false);

public sealed class WatchersEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/watchers/test-regex", TestRegexAsync)
            .WithTags("Watchers")
            .WithName("TestWatcherRegex")
            .Produces<TestWatcherRegexResultDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        var group = app.MapGroup("/api/v1/feeds/{feedSlug}/watchers")
            .WithTags("Watchers");

        group.MapGet("/", ListAsync)
            .WithName("ListFeedWatchers")
            .Produces<IReadOnlyList<WatcherDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapGet("/{watcherId:guid}", GetByIdAsync)
            .WithName("GetFeedWatcher")
            .Produces<WatcherDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPut("/", SaveAsync)
            .WithName("SaveFeedWatcher")
            .Produces<WatcherDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/{watcherId:guid}", DeleteAsync)
            .WithName("DeleteFeedWatcher")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPost("/{watcherId:guid}/run", RunAsync)
            .WithName("RunFeedWatcher")
            .Produces<WatcherRunResultDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> TestRegexAsync(
        TestWatcherRegexRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        WatcherService watcherService,
        CancellationToken ct)
    {
        Guid? allowedFeedId = null;
        if (!string.IsNullOrWhiteSpace(request.FeedSlug))
        {
            var feed = await feedService.FindBySlugAsync(request.FeedSlug, ct);
            if (feed is null)
                return ApiErrorResults.NotFound($"Feed '{request.FeedSlug}' was not found.", httpContext);

            var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
                httpContext, rbac, feed, Permissions.WatcherManage, null, ct);
            if (denied is not null)
                return denied;

            allowedFeedId = feed.Id;
        }
        else
        {
            var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
                httpContext, rbac, Permissions.WatcherManage, ct);
            if (denied is not null)
                return denied;
        }

        var result = await watcherService.TestRegexAsync(
            new TestWatcherRegexCommand(
                request.Provider,
                request.SourceUrl,
                request.AssetRegex,
                request.SecretToken,
                request.WatcherId,
                request.MaxReleases),
            allowedFeedId,
            ct);

        return Results.Ok(result);
    }

    private static async Task<IResult> ListAsync(
        string feedSlug,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        WatcherService watcherService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.WatcherManage, null, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await watcherService.ListForFeedAsync(feed, ct));
    }

    private static async Task<IResult> GetByIdAsync(
        string feedSlug,
        Guid watcherId,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        WatcherService watcherService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.WatcherManage, null, ct);
        if (denied is not null)
            return denied;

        var dto = await watcherService.GetAsync(feed, watcherId, ct);
        return dto is null
            ? ApiErrorResults.NotFound($"Watcher '{watcherId}' was not found in feed '{feedSlug}'.", httpContext)
            : Results.Ok(dto);
    }

    private static async Task<IResult> SaveAsync(
        string feedSlug,
        SaveWatcherRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        WatcherService watcherService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var packageId = request.PackageIdentifier.Trim();
        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.WatcherManage, packageId, ct);
        if (denied is not null)
            return denied;

        var normalizedRegex = string.IsNullOrWhiteSpace(request.AssetRegex) ? null : request.AssetRegex.Trim();
        var normalizedUrl = request.SourceUrl.Trim();

        // Authorize AutoPublish inside the SaveAsync transaction against the locked row (prevents TOCTOU).
        var saved = await watcherService.SaveAsync(
            feed,
            new SaveWatcherCommand(
                packageId,
                request.Provider,
                request.SourceUrl,
                request.AssetRegex,
                request.SecretToken,
                request.ClearSecret,
                request.CronExpression,
                request.AutoPublish,
                request.Enabled),
            async (existing, innerCt) =>
            {
                if (!request.AutoPublish)
                    return true;

                var keepsAutoPublishSource =
                    existing is { AutoPublish: true } &&
                    (!request.Enabled || existing.Enabled) &&
                    existing.Provider == request.Provider &&
                    string.Equals(existing.SourceUrl, normalizedUrl, StringComparison.Ordinal) &&
                    string.Equals(existing.AssetRegex, normalizedRegex, StringComparison.Ordinal);

                return keepsAutoPublishSource ||
                       await rbac.HasPermissionAsync(userId, Permissions.PackagePublish, feed.Id, packageId, innerCt);
            },
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "watcher.saved",
            "UpstreamWatcher",
            saved.Id.ToString("D"),
            new { feed = feed.Slug, saved.PackageIdentifier, provider = saved.Provider.ToString(), saved.Enabled },
            ct: ct);

        return Results.Ok(saved);
    }

    private static async Task<IResult> DeleteAsync(
        string feedSlug,
        Guid watcherId,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        WatcherService watcherService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.WatcherManage, null, ct);
        if (denied is not null)
            return denied;

        await watcherService.DeleteAsync(feed, watcherId, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "watcher.deleted",
            "UpstreamWatcher",
            watcherId.ToString("D"),
            new { feed = feed.Slug },
            ct: ct);

        return Results.NoContent();
    }

    private static async Task<IResult> RunAsync(
        string feedSlug,
        Guid watcherId,
        RunWatcherRequest? request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        WatcherService watcherService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.WatcherManage, null, ct);
        if (denied is not null)
            return denied;

        var existing = await watcherService.GetAsync(feed, watcherId, ct);
        if (existing is null)
            return ApiErrorResults.NotFound($"Watcher '{watcherId}' was not found in feed '{feedSlug}'.", httpContext);

        var canPublish = await rbac.HasPermissionAsync(
            userId, Permissions.PackagePublish, feed.Id, existing.PackageIdentifier, ct);

        var result = await watcherService.RunWatcherAsync(
            feed, watcherId, request?.Force ?? false, userId, canPublish, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "watcher.executed",
            "UpstreamWatcher",
            watcherId.ToString("D"),
            new
            {
                feed = feed.Slug,
                result.PackageIdentifier,
                result.NewVersionDetected,
                result.DetectedVersion,
                result.MatchedAssetCount,
            },
            ct: ct);

        return Results.Ok(result);
    }
}
