using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using WingKitty.Api.Infrastructure;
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

public sealed class UploadsEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/uploads")
            .WithTags("Uploads");

        group.MapPost("/init", InitUploadAsync)
            .WithName("InitChunkedUpload")
            .Produces<InitUploadResult>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapGet("/{uploadId:guid}", GetUploadStatusAsync)
            .WithName("GetChunkedUploadStatus")
            .Produces<UploadSessionStatusResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapPut("/{uploadId:guid}/parts/{partNumber:int}", UploadPartAsync)
            .WithName("UploadChunkPart")
            .WithMetadata(new DisableRequestSizeLimitAttribute())
            .Produces<MultipartPartResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status413PayloadTooLarge);

        group.MapPost("/{uploadId:guid}/complete", CompleteUploadAsync)
            .WithName("CompleteChunkedUpload")
            .Produces<CompleteUploadResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapDelete("/{uploadId:guid}", AbortUploadAsync)
            .WithName("AbortChunkedUpload")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> InitUploadAsync(
        InitUploadRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        UploadService uploadService,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        if (!await rbac.HasAnyFeedScopePermissionAsync(userId.Value, Permissions.PackageUpload, request.FeedId, ct))
        {
            return ApiErrorResults.Forbidden(
                $"Missing required permission '{Permissions.PackageUpload}'.",
                httpContext);
        }

        var result = await uploadService.InitUploadAsync(
            request.FeedId,
            userId.Value,
            request.FileName,
            request.ContentType,
            request.ExpectedSizeBytes,
            ct);

        return Results.Created($"/api/v1/uploads/{result.UploadId}", result);
    }

    private static async Task<IResult> GetUploadStatusAsync(
        Guid uploadId,
        HttpContext httpContext,
        IRbacService rbac,
        UploadService uploadService,
        CancellationToken ct)
    {
        var session = await uploadService.FindSessionAsync(uploadId, ct);
        if (session is null)
            return ApiErrorResults.NotFound($"Upload session '{uploadId}' was not found.", httpContext);

        var denied = await CheckSessionAccessAsync(httpContext, rbac, session.FeedId, session.InitiatedByUserId, ct);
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
        IRbacService rbac,
        UploadService uploadService,
        IOptions<WingKittyOptions> options,
        CancellationToken ct)
    {
        var session = await uploadService.FindSessionAsync(uploadId, ct);
        if (session is null)
            return ApiErrorResults.NotFound($"Upload session '{uploadId}' was not found.", httpContext);

        var denied = await CheckSessionAccessAsync(httpContext, rbac, session.FeedId, session.InitiatedByUserId, ct);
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
        IRbacService rbac,
        UploadService uploadService,
        CancellationToken ct)
    {
        var session = await uploadService.FindSessionAsync(uploadId, ct);
        if (session is null)
            return ApiErrorResults.NotFound($"Upload session '{uploadId}' was not found.", httpContext);

        var denied = await CheckSessionAccessAsync(httpContext, rbac, session.FeedId, session.InitiatedByUserId, ct);
        if (denied is not null)
            return denied;

        var completed = await uploadService.CompleteUploadAsync(uploadId, request?.ExpectedSha256, ct);
        return Results.Ok(completed);
    }

    private static async Task<IResult> AbortUploadAsync(
        Guid uploadId,
        HttpContext httpContext,
        IRbacService rbac,
        UploadService uploadService,
        CancellationToken ct)
    {
        var session = await uploadService.FindSessionAsync(uploadId, ct);
        if (session is null)
            return Results.NoContent();

        var denied = await CheckSessionAccessAsync(httpContext, rbac, session.FeedId, session.InitiatedByUserId, ct);
        if (denied is not null)
            return denied;

        await uploadService.AbortUploadAsync(uploadId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult?> CheckSessionAccessAsync(
        HttpContext httpContext,
        IRbacService rbac,
        Guid feedId,
        Guid? ownerUserId,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        if (!userId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        if (ownerUserId.HasValue && ownerUserId.Value != userId.Value)
        {
            var isFeedManager = await rbac.HasPermissionAsync(userId.Value, Permissions.FeedManage, feedId, null, ct);
            if (!isFeedManager)
                return ApiErrorResults.Forbidden("Upload session belongs to another user.", httpContext);
        }

        if (!await rbac.HasAnyFeedScopePermissionAsync(userId.Value, Permissions.PackageUpload, feedId, ct))
        {
            return ApiErrorResults.Forbidden(
                $"Missing required permission '{Permissions.PackageUpload}'.",
                httpContext);
        }

        return null;
    }
}
