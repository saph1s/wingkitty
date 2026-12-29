using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Features.Uploads;
using WingKitty.Core.Options;
using WingKitty.Core.Security;
using WingKitty.Core.Storage;

namespace WingKitty.Api.Endpoints.Uploads;

public sealed record InitUploadRequest(
    [property: Required] Guid FeedId,
    [property: Required, StringLength(512, MinimumLength = 1)]
    string FileName,
    [property: StringLength(256)] string? ContentType = "application/octet-stream",
    [property: Range(0, long.MaxValue)] long ExpectedSizeBytes = 0);

public sealed record CompleteUploadRequest(
    [property: StringLength(64)] string? ExpectedSha256 = null);

public sealed record RepackageMsiBlobItemRequest(
    [property: Required, StringLength(64, MinimumLength = 64)]
    string BlobSha256,
    [property: StringLength(256)] string? RelativePath = null);

public sealed record RepackageMsiRequest(
    [property: Required] Guid FeedId,
    [property: Required, StringLength(64, MinimumLength = 64)]
    string PrimaryMsiBlobSha256,
    [property: StringLength(256)] string? PrimaryMsiFileName = null,
    [property: Required, MaxLength(64)] IReadOnlyList<RepackageMsiBlobItemRequest> Transforms = null!,
    [property: MaxLength(64)] IReadOnlyList<RepackageMsiBlobItemRequest>? CompanionFiles = null,
    [property: StringLength(256)] string? OutputFileName = null);

public sealed class UploadsEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/uploads")
            .WithTags("Uploads");

        group.MapPost("/init", InitUploadAsync)
            .WithName("InitChunkedUpload")
            .RequireFeedTokenCidr(ResolveInitUploadCidrTargets)
            .Produces<InitUploadResult>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapGet("/{uploadId:guid}", GetUploadStatusAsync)
            .WithName("GetChunkedUploadStatus")
            .RequireFeedTokenCidr(ResolveUploadSessionCidrTargets)
            .Produces<UploadSessionStatusResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPut("/{uploadId:guid}/parts/{partNumber:int}", UploadPartAsync)
            .WithName("UploadChunkPart")
            .RequireFeedTokenCidr(ResolveUploadSessionCidrTargets)
            .WithMetadata(new DisableRequestSizeLimitAttribute())
            .Produces<MultipartPartResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status413PayloadTooLarge);

        group.MapPost("/{uploadId:guid}/complete", CompleteUploadAsync)
            .WithName("CompleteChunkedUpload")
            .RequireFeedTokenCidr(ResolveUploadSessionCidrTargets)
            .Produces<CompleteUploadResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/{uploadId:guid}", AbortUploadAsync)
            .WithName("AbortChunkedUpload")
            .RequireFeedTokenCidr(ResolveUploadSessionCidrTargets)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized);

        group.MapPost("/blobs/{sha256}/analyze", AnalyzeBlobAsync)
            .WithName("AnalyzeUploadedBlob")
            .RequireFeedTokenCidr(ResolveAnalyzeBlobCidrTargets)
            .Produces<BlobAnalysisResponse>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPost("/repackage-msi", RepackageMsiAsync)
            .WithName("RepackageMsiBundle")
            .RequireFeedTokenCidr(ResolveRepackageCidrTargets)
            .Produces<MsiRepackageResponse>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> InitUploadAsync(
        InitUploadRequest request,
        HttpContext httpContext,
        UploadService uploadService,
        CancellationToken ct)
    {
        if (request.FeedId == Guid.Empty)
            return ApiErrorResults.BadRequest("A non-empty 'feedId' is required.", httpContext);

        var (actor, denied) = await CheckFeedUploadAccessAsync(httpContext, request.FeedId, ct);
        if (denied is not null)
            return denied;

        var result = await uploadService.InitUploadAsync(
            request.FeedId,
            actor!.UserId,
            request.FileName,
            request.ContentType,
            request.ExpectedSizeBytes,
            ct);

        return Results.Created($"/api/v1/uploads/{result.UploadId}", result);
    }

    private static async Task<IResult> GetUploadStatusAsync(
        Guid uploadId,
        HttpContext httpContext,
        UploadService uploadService,
        CancellationToken ct)
    {
        if (!HasAnyCredentials(httpContext))
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var session = await uploadService.FindSessionAsync(uploadId, ct);
        if (session is null)
            return ApiErrorResults.NotFound($"Upload session '{uploadId}' was not found.", httpContext);

        var denied = await CheckSessionAccessAsync(httpContext, session.FeedId, session.InitiatedByUserId, ct);
        if (denied is not null)
            return denied;

        var status = await uploadService.GetStatusAsync(uploadId, ct);
        return status is null
            ? ApiErrorResults.NotFound($"Upload session '{uploadId}' was not found.", httpContext)
            : Results.Ok(status);
    }

    private static async Task<IResult> UploadPartAsync(
        Guid uploadId,
        int partNumber,
        HttpContext httpContext,
        UploadService uploadService,
        IOptions<WingKittyOptions> options,
        CancellationToken ct)
    {
        if (!HasAnyCredentials(httpContext))
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var session = await uploadService.FindSessionAsync(uploadId, ct);
        if (session is null)
            return ApiErrorResults.NotFound($"Upload session '{uploadId}' was not found.", httpContext);

        var denied = await CheckSessionAccessAsync(httpContext, session.FeedId, session.InitiatedByUserId, ct);
        if (denied is not null)
            return denied;

        var maxChunk = Math.Max(1024L * 1024L, options.Value.Storage.MaxChunkSizeBytes);
        if (httpContext.Request.ContentLength > maxChunk)
        {
            return Results.Json(
                new ApiErrorResponse(
                    "chunk_too_large",
                    $"Chunk size exceeds maximum allowed limit of {maxChunk} bytes.",
                    null,
                    httpContext.TraceIdentifier),
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var result = await uploadService.UploadPartAsync(
            uploadId,
            partNumber,
            httpContext.Request.Body,
            httpContext.Request.ContentLength,
            ct);

        return Results.Ok(result);
    }

    private static async Task<IResult> CompleteUploadAsync(
        Guid uploadId,
        CompleteUploadRequest? request,
        HttpContext httpContext,
        UploadService uploadService,
        CancellationToken ct)
    {
        if (!HasAnyCredentials(httpContext))
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var session = await uploadService.FindSessionAsync(uploadId, ct);
        if (session is null)
            return ApiErrorResults.NotFound($"Upload session '{uploadId}' was not found.", httpContext);

        var denied = await CheckSessionAccessAsync(httpContext, session.FeedId, session.InitiatedByUserId, ct);
        if (denied is not null)
            return denied;

        var completed = await uploadService.CompleteUploadAsync(uploadId, request?.ExpectedSha256, ct);
        return Results.Ok(completed);
    }

    private static async Task<IResult> AbortUploadAsync(
        Guid uploadId,
        HttpContext httpContext,
        UploadService uploadService,
        CancellationToken ct)
    {
        if (!HasAnyCredentials(httpContext))
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var session = await uploadService.FindSessionAsync(uploadId, ct);
        if (session is null)
            return Results.NoContent();

        var denied = await CheckSessionAccessAsync(httpContext, session.FeedId, session.InitiatedByUserId, ct);
        if (denied is not null)
            return denied;

        await uploadService.AbortUploadAsync(uploadId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> AnalyzeBlobAsync(
        string sha256,
        Guid? feedId,
        HttpContext httpContext,
        BlobAnalysisService analysisService,
        CancellationToken ct)
    {
        if (!feedId.HasValue || feedId.Value == Guid.Empty)
        {
            return ApiErrorResults.BadRequest("Query parameter 'feedId' is required to analyze an uploaded blob.",
                httpContext);
        }

        var (_, denied) = await CheckFeedUploadAccessAsync(httpContext, feedId.Value, ct);
        if (denied is not null)
            return denied;

        var analysis = await analysisService.AnalyzeBlobAsync(
            sha256, persistIconBlob: false, requiredFeedId: feedId.Value, cancellationToken: ct);
        return Results.Ok(analysis);
    }

    private static async Task<IResult> RepackageMsiAsync(
        RepackageMsiRequest request,
        HttpContext httpContext,
        MsiRepackageService repackageService,
        CancellationToken ct)
    {
        if (request.FeedId == Guid.Empty)
            return ApiErrorResults.BadRequest("A non-empty 'feedId' is required.", httpContext);

        var (actor, denied) = await CheckFeedUploadAccessAsync(httpContext, request.FeedId, ct);
        if (denied is not null)
            return denied;

        var result = await repackageService.RepackageAsync(
            new MsiRepackageCommand(
                request.FeedId,
                request.PrimaryMsiBlobSha256,
                request.PrimaryMsiFileName,
                request.Transforms.Select(t => new RepackageBlobReference(t.BlobSha256, t.RelativePath)).ToArray(),
                (request.CompanionFiles ?? []).Select(c => new RepackageBlobReference(c.BlobSha256, c.RelativePath))
                .ToArray(),
                request.OutputFileName),
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "package.msi_repackaged",
            "Blob",
            result.BlobSha256,
            new
            {
                request.FeedId,
                result.PrimaryMsiRelativePath,
                result.TransformRelativePaths,
                result.ZipFileName,
            },
            actorNameOverride: actor!.ActorName,
            ct: ct);

        return Results.Ok(result);
    }

    private static IEnumerable<FeedCidrTarget> ResolveInitUploadCidrTargets(EndpointFilterInvocationContext context)
    {
        var initReq = context.Arguments.OfType<InitUploadRequest>().FirstOrDefault();
        if (initReq is not null)
            yield return FeedCidrTarget.ById(initReq.FeedId);
    }

    private static IEnumerable<FeedCidrTarget> ResolveUploadSessionCidrTargets(EndpointFilterInvocationContext context)
    {
        // Strictly resolve from route {uploadId} — never inspect query string parameters.
        var uploadIdRaw = context.HttpContext.GetRouteValue("uploadId")?.ToString();
        if (Guid.TryParse(uploadIdRaw, out var uploadId))
            yield return FeedCidrTarget.ByUploadSession(uploadId);
    }

    private static IEnumerable<FeedCidrTarget> ResolveAnalyzeBlobCidrTargets(EndpointFilterInvocationContext context)
    {
        var queryFeedIdRaw = context.HttpContext.Request.Query["feedId"].FirstOrDefault();
        if (Guid.TryParse(queryFeedIdRaw, out var queryFeedId))
            yield return FeedCidrTarget.ById(queryFeedId);
    }

    private static IEnumerable<FeedCidrTarget> ResolveRepackageCidrTargets(EndpointFilterInvocationContext context)
    {
        var repackReq = context.Arguments.OfType<RepackageMsiRequest>().FirstOrDefault();
        if (repackReq is not null)
            yield return FeedCidrTarget.ById(repackReq.FeedId);
    }

    private static bool HasAnyCredentials(HttpContext httpContext) =>
        httpContext.User.GetUserId().HasValue ||
        !string.IsNullOrWhiteSpace(EndpointAuth.TryExtractFeedToken(httpContext));

    private static async Task<(FeedActionActor? Actor, IResult? Denied)> CheckFeedUploadAccessAsync(
        HttpContext httpContext,
        Guid feedId,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (userId.HasValue)
        {
            var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
            var canUpload =
                await rbac.HasAnyFeedScopePermissionAsync(userId.Value, Permissions.PackageUpload, feedId, ct);
            var canPublish =
                await rbac.HasAnyFeedScopePermissionAsync(userId.Value, Permissions.PackagePublish, feedId, ct);
            if (!canUpload && !canPublish)
            {
                return (null, ApiErrorResults.Forbidden(
                    $"Missing required permission '{Permissions.PackageUpload}'.",
                    httpContext));
            }

            return (new FeedActionActor(userId.Value, EndpointAuth.GetActorName(httpContext), false, canPublish), null);
        }

        var rawToken = EndpointAuth.TryExtractFeedToken(httpContext);
        if (!string.IsNullOrWhiteSpace(rawToken))
        {
            var tokenService = httpContext.RequestServices.GetRequiredService<FeedTokenService>();
            var validated = await tokenService.ValidateTokenWithDetailsAsync(feedId, rawToken, ["feed:push"], ct);
            if (validated.IsValid)
            {
                var prefix = validated.Prefix ?? rawToken[..Math.Min(12, rawToken.Length)];
                return (new FeedActionActor(null, $"token:{prefix}", true, false), null);
            }

            return (null, ApiErrorResults.Unauthorized(
                "Invalid or insufficiently scoped feed token (requires 'feed:push').", httpContext));
        }

        return (null, ApiErrorResults.Unauthorized(ctx: httpContext));
    }

    private static async Task<IResult?> CheckSessionAccessAsync(
        HttpContext httpContext,
        Guid feedId,
        Guid? ownerUserId,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (userId.HasValue)
        {
            var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
            if (ownerUserId.HasValue && ownerUserId.Value != userId.Value)
            {
                var isFeedManager =
                    await rbac.HasPermissionAsync(userId.Value, Permissions.FeedManage, feedId, null, ct);
                if (!isFeedManager)
                    return ApiErrorResults.Forbidden("Upload session belongs to another user.", httpContext);
            }

            if (!await rbac.HasAnyFeedScopePermissionAsync(userId.Value, Permissions.PackageUpload, feedId, ct) &&
                !await rbac.HasAnyFeedScopePermissionAsync(userId.Value, Permissions.PackagePublish, feedId, ct))
            {
                return ApiErrorResults.Forbidden(
                    $"Missing required permission '{Permissions.PackageUpload}'.",
                    httpContext);
            }

            return null;
        }

        var rawToken = EndpointAuth.TryExtractFeedToken(httpContext);
        if (!string.IsNullOrWhiteSpace(rawToken))
        {
            if (ownerUserId.HasValue)
                return ApiErrorResults.Forbidden("Feed tokens cannot access user-owned upload sessions.", httpContext);

            var tokenService = httpContext.RequestServices.GetRequiredService<FeedTokenService>();
            var validated = await tokenService.ValidateTokenWithDetailsAsync(feedId, rawToken, ["feed:push"], ct);
            if (validated.IsValid)
                return null;

            return ApiErrorResults.Unauthorized(
                "Invalid or insufficiently scoped feed token (requires 'feed:push').", httpContext);
        }

        return ApiErrorResults.Unauthorized(ctx: httpContext);
    }
}
