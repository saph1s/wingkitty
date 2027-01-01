using System.ComponentModel.DataAnnotations;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.GitOps;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.GitOps;

public sealed record SaveGitOpsRepositoryRequest(
    [property: Required, StringLength(128, MinimumLength = 1)] string Name,
    UpstreamKind Provider,
    [property: Required, StringLength(1024, MinimumLength = 1)] string RepositoryUrl,
    [property: Required, StringLength(128, MinimumLength = 1)] string Branch = "main",
    [property: StringLength(512)] string ManifestsPath = "manifests",
    [property: StringLength(512)] string? WebhookSecret = null,
    [property: StringLength(512)] string? AccessToken = null,
    bool ClearAccessToken = false,
    bool AutoPublish = false,
    bool Enabled = true);

public sealed partial class GitOpsEndpoints : IEndpointModule
{
    private const int MaxWebhookBodyBytes = 2 * 1024 * 1024;

    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/feeds/{feedSlug}/gitops")
            .WithTags("GitOps");

        group.MapGet("/", ListAsync)
            .WithName("ListGitOpsRepositories")
            .Produces<IReadOnlyList<GitOpsRepositoryDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPost("/", CreateAsync)
            .WithName("CreateGitOpsRepository")
            .Produces<GitOpsRepositoryDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapPut("/{repoId:guid}", UpdateAsync)
            .WithName("UpdateGitOpsRepository")
            .Produces<GitOpsRepositoryDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/{repoId:guid}", DeleteAsync)
            .WithName("DeleteGitOpsRepository")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPost("/{repoId:guid}/sync", SyncNowAsync)
            .WithName("SyncGitOpsRepository")
            .Produces<GitOpsSyncResultDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        app.MapPost("/api/v1/gitops/webhooks/{repoId:guid}", HandleWebhookAsync)
            .WithTags("GitOps")
            .WithName("HandleGitOpsWebhook")
            .AllowAnonymous()
            .RequireRateLimiting("webhook")
            .Produces<GitOpsSyncResultDto>(StatusCodes.Status200OK)
            .Produces<GitOpsSyncResultDto>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorResponse>(StatusCodes.Status413PayloadTooLarge)
            .Produces<ApiErrorResponse>(StatusCodes.Status429TooManyRequests)
            .Produces<ApiErrorResponse>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> ListAsync(
        string feedSlug,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        GitOpsSyncService gitOps,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await gitOps.ListForFeedAsync(feed, ct));
    }

    private static async Task<IResult> CreateAsync(
        string feedSlug,
        SaveGitOpsRepositoryRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        GitOpsSyncService gitOps,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        // Prevent privilege escalation: enabling AutoPublish requires full-feed package.publish.
        if (request.AutoPublish &&
            !await rbac.HasPermissionAsync(userId, Permissions.PackagePublish, feed.Id, null, ct))
        {
            return ApiErrorResults.Forbidden(
                "Enabling 'autoPublish' on a GitOps repository requires full-feed 'package.publish' permission.",
                httpContext);
        }

        if (string.IsNullOrWhiteSpace(request.WebhookSecret))
        {
            return ApiErrorResults.BadRequest(
                "WebhookSecret is required and cannot be empty or whitespace.", httpContext);
        }

        var created = await gitOps.CreateAsync(feed, ToCommand(request), ct);
        await EndpointAuth.RecordAuditAsync(
            httpContext, "gitops.repository_created", "GitOpsRepository", created.Id.ToString("D"),
            new
            {
                feed = feed.Slug,
                created.Name,
                provider = created.Provider.ToString(),
                created.AutoPublish,
                created.RepositoryUrl,
                created.Branch,
                created.ManifestsPath,
                accessTokenUpdated = !request.ClearAccessToken && !string.IsNullOrWhiteSpace(request.AccessToken),
                accessTokenCleared = request.ClearAccessToken,
                webhookSecretUpdated = true,
            },
            ct: ct);

        return Results.Created($"/api/v1/feeds/{feed.Slug}/gitops/{created.Id}", created);
    }

    private static async Task<IResult> UpdateAsync(
        string feedSlug,
        Guid repoId,
        SaveGitOpsRepositoryRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        GitOpsSyncService gitOps,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        var normalizedPath = GitOpsSyncService.NormalizeManifestsPath(request.ManifestsPath);
        var normalizedUrl = request.RepositoryUrl.Trim();
        var normalizedBranch = request.Branch.Trim();
        var rotatesWebhookSecret = !string.IsNullOrWhiteSpace(request.WebhookSecret);
        var changesAccessToken = request.ClearAccessToken || !string.IsNullOrWhiteSpace(request.AccessToken);

        // Authorize AutoPublish inside the UpdateAsync transaction against the locked row (prevents TOCTOU).
        var updated = await gitOps.UpdateAsync(
            feed,
            repoId,
            ToCommand(request),
            async (existing, innerCt) =>
            {
                if (!request.AutoPublish)
                    return true;

                var keepsAutoPublishSource =
                    existing.AutoPublish &&
                    (!request.Enabled || existing.Enabled) &&
                    !rotatesWebhookSecret &&
                    !changesAccessToken &&
                    existing.Provider == request.Provider &&
                    string.Equals(existing.RepositoryUrl, normalizedUrl, StringComparison.Ordinal) &&
                    string.Equals(existing.Branch, normalizedBranch, StringComparison.Ordinal) &&
                    string.Equals(existing.ManifestsPath, normalizedPath, StringComparison.Ordinal);

                return keepsAutoPublishSource ||
                       await rbac.HasPermissionAsync(userId, Permissions.PackagePublish, feed.Id, null, innerCt);
            },
            ct);
        await EndpointAuth.RecordAuditAsync(
            httpContext, "gitops.repository_updated", "GitOpsRepository", updated.Id.ToString("D"),
            new
            {
                feed = feed.Slug,
                updated.Name,
                updated.Enabled,
                updated.AutoPublish,
                updated.RepositoryUrl,
                updated.Branch,
                updated.ManifestsPath,
                accessTokenUpdated = !request.ClearAccessToken && !string.IsNullOrWhiteSpace(request.AccessToken),
                accessTokenCleared = request.ClearAccessToken,
                webhookSecretUpdated = rotatesWebhookSecret,
            },
            ct: ct);

        return Results.Ok(updated);
    }

    private static async Task<IResult> DeleteAsync(
        string feedSlug,
        Guid repoId,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        GitOpsSyncService gitOps,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        await gitOps.DeleteAsync(feed, repoId, ct);
        await EndpointAuth.RecordAuditAsync(
            httpContext, "gitops.repository_deleted", "GitOpsRepository", repoId.ToString("D"),
            new { feed = feed.Slug }, ct: ct);

        return Results.NoContent();
    }

    private static async Task<IResult> SyncNowAsync(
        string feedSlug,
        Guid repoId,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        GitOpsSyncService gitOps,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedManage, null, ct);
        if (denied is not null)
            return denied;

        // Evaluate package.publish per PackageIdentifier so prefix-scoped roles cannot publish unrelated packages.
        var result = await gitOps.SyncRepositoryAsync(
            feed,
            repoId,
            userId,
            (packageId, innerCt) => rbac.HasPermissionAsync(
                userId, Permissions.PackagePublish, feed.Id, packageId, innerCt),
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext, "gitops.repository_synced", "GitOpsRepository", repoId.ToString("D"),
            new { feed = feed.Slug, result.ImportedCount, result.SkippedExistingCount, result.ErrorCount }, ct: ct);

        return Results.Ok(result);
    }

    private static async Task<IResult> HandleWebhookAsync(
        Guid repoId,
        HttpContext httpContext,
        GitOpsSyncService gitOps,
        GitOpsWebhookChannel webhookQueue,
        ILogger<GitOpsEndpoints> logger,
        CancellationToken ct)
    {
        if (httpContext.Request.ContentLength is long contentLength && contentLength > MaxWebhookBodyBytes)
        {
            return Results.Json(
                new ApiErrorResponse("payload_too_large", "Webhook body exceeds 2 MiB limit.", null,
                    httpContext.TraceIdentifier),
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        if (!await gitOps.RepositoryExistsAsync(repoId, ct))
        {
            LogWebhookVerificationFailed(logger, repoId);
            return ApiErrorResults.Forbidden("Invalid GitOps webhook signature or token.", httpContext);
        }

        var (bodyBytes, tooLarge) = await ReadBodyBoundedAsync(httpContext.Request.Body, MaxWebhookBodyBytes, ct);
        if (tooLarge)
        {
            return Results.Json(
                new ApiErrorResponse("payload_too_large", "Webhook body exceeds 2 MiB limit.", null,
                    httpContext.TraceIdentifier),
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var hubSig = httpContext.Request.Headers["X-Hub-Signature-256"].FirstOrDefault();
        var gitlabToken = httpContext.Request.Headers["X-Gitlab-Token"].FirstOrDefault();
        var githubEvent = httpContext.Request.Headers["X-GitHub-Event"].FirstOrDefault();
        var gitlabEvent = httpContext.Request.Headers["X-Gitlab-Event"].FirstOrDefault();
        var deliveryId = httpContext.Request.Headers["X-GitHub-Delivery"].FirstOrDefault();

        try
        {
            var (workItem, immediateResult) = await gitOps.PrepareWebhookAsync(
                repoId, bodyBytes, hubSig, gitlabToken, githubEvent, gitlabEvent, ct);

            if (workItem is null)
                return Results.Ok(immediateResult);

            if (!webhookQueue.TryRegisterDelivery(repoId, deliveryId))
            {
                return Results.Ok(new GitOpsSyncResultDto(
                    repoId, true, workItem.CommitSha, 0, 0, 0, ["Duplicate webhook delivery ignored."]));
            }

            if (!webhookQueue.TryEnqueue(workItem))
            {
                return Results.Json(
                    new ApiErrorResponse("queue_full", "GitOps webhook queue is full. Please retry shortly.", null,
                        httpContext.TraceIdentifier),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Accepted(value: immediateResult);
        }
        catch (UnauthorizedAccessException)
        {
            LogWebhookVerificationFailed(logger, repoId);
            throw;
        }
    }

    private static async Task<(byte[] Body, bool TooLarge)> ReadBodyBoundedAsync(
        Stream stream,
        int maxBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read <= 0)
                break;

            total += read;
            if (total > maxBytes)
                return ([], true);

            ms.Write(buffer, 0, read);
        }

        return (ms.ToArray(), false);
    }

    private static SaveGitOpsRepositoryCommand ToCommand(SaveGitOpsRepositoryRequest r) =>
        new(
            r.Name,
            r.Provider,
            r.RepositoryUrl,
            r.Branch,
            r.ManifestsPath,
            r.WebhookSecret,
            r.AccessToken,
            r.ClearAccessToken,
            r.AutoPublish,
            r.Enabled);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Rejected GitOps webhook delivery for repository {RepoId}: invalid signature or token")]
    private static partial void LogWebhookVerificationFailed(ILogger logger, Guid repoId);
}
