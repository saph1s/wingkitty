using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Options;
using WingKitty.Core.Storage;

namespace WingKitty.Api.Endpoints.Downloads;

public sealed class DownloadEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        app.MapMethods("/dl/{token}/{filename}", [HttpMethods.Get, HttpMethods.Head], DownloadBlobAsync)
            .AllowAnonymous()
            .ExcludeFromDescription();
    }

    internal readonly record struct DownloadServices(
        IDownloadUrlGenerator UrlGenerator,
        AppDbContext Db,
        IBlobStore BlobStore,
        DownloadStatsService StatsService,
        IOptions<WingKittyOptions> Options);

    private static async Task<IResult> DownloadBlobAsync(
        string token,
        HttpContext httpContext,
        [AsParameters] DownloadServices services,
        CancellationToken cancellationToken)
    {
        var (urlGenerator, db, blobStore, statsService, options) = services;
        if (!urlGenerator.TryUnprotectDownloadToken(token, out var payload) || payload is null)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var blob = await db.Blobs
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Sha256 == payload.Sha256, cancellationToken);

        if (blob is null)
            return Results.NotFound();

        var etagValue = $"\"{blob.Sha256}\"";
        var entityTag = new EntityTagHeaderValue(etagValue);

        if (httpContext.Request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var ifNoneMatch) &&
            EntityTagHeaderValue.TryParseList(ifNoneMatch, out var clientTags) &&
            clientTags.Any(t => t.Equals(entityTag)))
        {
            httpContext.Response.Headers.ETag = etagValue;
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        // Always derive Content-Disposition filename from the DataProtection-signed token, never the untrusted route segment.
        var safeDownloadName = BlobStorageKey.SanitizeFileName(payload.FileName, blob.OriginalFileName);
        var isHead = HttpMethods.IsHead(httpContext.Request.Method);
        var rangeHeader = httpContext.Request.GetTypedHeaders().Range;
        var shouldRecordDownload = !isHead &&
                                   (rangeHeader is null ||
                                    rangeHeader.Ranges.Any(r => r.From is null or 0));

        httpContext.Response.Headers.AcceptRanges = "bytes";
        httpContext.Response.Headers.ETag = etagValue;
        httpContext.Response.Headers.CacheControl = "private, max-age=300";
        httpContext.Response.Headers.ContentDisposition =
            $"attachment; filename=\"{safeDownloadName}\"; filename*=UTF-8''{Uri.EscapeDataString(safeDownloadName)}";

        var storageOptions = options.Value.Storage;
        if (blobStore.Provider == BlobStorageProvider.Local &&
            !string.IsNullOrWhiteSpace(storageOptions.XAccelPrefix))
        {
            if (!await blobStore.ExistsAsync(blob.StorageKey, cancellationToken))
                return Results.NotFound();

            if (shouldRecordDownload)
            {
                await statsService.RecordDownloadAsync(
                    payload.FeedId,
                    payload.PackageId,
                    payload.PackageVersion,
                    ResolveRecordedBytes(blob.SizeBytes, rangeHeader),
                    cancellationToken);
            }

            var accelPrefix = storageOptions.XAccelPrefix.TrimEnd('/');
            httpContext.Response.Headers["X-Accel-Redirect"] = $"{accelPrefix}/{blob.StorageKey}";
            httpContext.Response.ContentType = blob.ContentType;
            return Results.Empty;
        }

        var localPath = blobStore.TryGetLocalFilePath(blob.StorageKey);
        if (localPath is not null)
        {
            if (shouldRecordDownload)
            {
                await statsService.RecordDownloadAsync(
                    payload.FeedId,
                    payload.PackageId,
                    payload.PackageVersion,
                    ResolveRecordedBytes(blob.SizeBytes, rangeHeader),
                    cancellationToken);
            }

            return Results.File(
                localPath,
                contentType: blob.ContentType,
                entityTag: entityTag,
                enableRangeProcessing: true);
        }

        if (isHead)
        {
            var exists = await blobStore.ExistsAsync(blob.StorageKey, cancellationToken);
            if (!exists)
                return Results.NotFound();

            httpContext.Response.ContentType = blob.ContentType;
            httpContext.Response.ContentLength = blob.SizeBytes;
            return Results.Empty;
        }

        long? rangeStart = null;
        long? rangeEnd = null;
        if (rangeHeader is { Ranges.Count: 1 })
        {
            var singleRange = rangeHeader.Ranges.First();
            rangeStart = singleRange.From;
            rangeEnd = singleRange.To;
        }

        BlobReadResult? blobStream;
        try
        {
            blobStream = await blobStore.OpenReadRangeAsync(blob.StorageKey, rangeStart, rangeEnd, cancellationToken);
        }
        catch (ArgumentOutOfRangeException)
        {
            httpContext.Response.Headers.ContentRange = $"bytes */{blob.SizeBytes}";
            return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }

        if (blobStream is null)
            return Results.NotFound();

        if (shouldRecordDownload)
        {
            await statsService.RecordDownloadAsync(
                payload.FeedId,
                payload.PackageId,
                payload.PackageVersion,
                blobStream.ContentLength,
                cancellationToken);
        }

        httpContext.Response.RegisterForDisposeAsync(blobStream);
        httpContext.Response.ContentLength = blobStream.ContentLength;

        if (blobStream.IsPartial && blobStream.RangeStart.HasValue && blobStream.RangeEnd.HasValue)
        {
            httpContext.Response.StatusCode = StatusCodes.Status206PartialContent;
            httpContext.Response.Headers.ContentRange =
                $"bytes {blobStream.RangeStart.Value}-{blobStream.RangeEnd.Value}/{blobStream.TotalSizeBytes}";
        }

        return Results.Stream(blobStream.Stream, blob.ContentType, enableRangeProcessing: false);
    }

    private static long ResolveRecordedBytes(long totalSize, RangeHeaderValue? rangeHeader)
    {
        if (rangeHeader is not { Ranges.Count: 1 })
            return totalSize;

        var single = rangeHeader.Ranges.First();
        if (single.From is 0 && single.To.HasValue)
            return Math.Min(totalSize, single.To.Value + 1);

        return totalSize;
    }
}
