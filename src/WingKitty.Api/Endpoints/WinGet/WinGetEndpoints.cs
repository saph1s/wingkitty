using System.Text.Json;
using WingKitty.Api.Middleware;
using WingKitty.Core.Features.WinGetSearch;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;

namespace WingKitty.Api.Endpoints.WinGet;

/// <summary>
/// Strict WinGet REST Source endpoints (<c>v1.4</c>–<c>v1.12</c>) using source-generated
/// <see cref="WinGetJsonContext"/> (PascalCase, omitting nulls and empty arrays) and official
/// <see cref="WinGetError"/> error arrays. Excluded from Management OpenAPI <c>/openapi/v1.json</c>.
/// </summary>
public sealed class WinGetEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        MapSourceGroup(app.MapGroup("/s/{feedSlug}/api"));
        MapSourceGroup(app.MapGroup("/s/{feedSlug}/t/{token}/api"));
    }

    private static void MapSourceGroup(RouteGroupBuilder group)
    {
        group.AllowAnonymous()
            .DisableValidation()
            .ExcludeFromDescription();

        group.MapGet("/information", GetInformationAsync);
        group.MapPost("/manifestSearch", SearchManifestsAsync);
        group.MapGet("/packageManifests/{packageIdentifier}", GetPackageManifestAsync);
    }

    private static async Task<IResult> GetInformationAsync(
        HttpContext httpContext,
        WinGetInformationService infoService,
        CancellationToken cancellationToken)
    {
        if (!TryGetWinGetContext(httpContext, out var wgContext))
            return WinGetErrorResult(StatusCodes.Status404NotFound, "Source feed context is unavailable.");

        var response = await infoService.GetInformationAsync(
            wgContext.Feed,
            wgContext.NegotiatedVersion,
            cancellationToken);

        return WinGetJsonResult(response);
    }

    private static async Task<IResult> SearchManifestsAsync(
        HttpContext httpContext,
        WinGetManifestSearchService searchService,
        CancellationToken cancellationToken)
    {
        if (!TryGetWinGetContext(httpContext, out var wgContext))
            return WinGetErrorResult(StatusCodes.Status404NotFound, "Source feed context is unavailable.");

        ManifestSearchRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<ManifestSearchRequest>(
                httpContext.Request.Body,
                WinGetJsonSerializer.Options,
                cancellationToken);
        }
        catch (JsonException)
        {
            return WinGetErrorResult(StatusCodes.Status400BadRequest, "Malformed manifestSearch JSON payload.");
        }

        request ??= new ManifestSearchRequest();

        var continuationToken = httpContext.Request.Headers["ContinuationToken"].FirstOrDefault()
                                ?? httpContext.Request.Query["ContinuationToken"].FirstOrDefault();

        var response = await searchService.SearchAsync(
            wgContext.Feed,
            request,
            continuationToken,
            httpContext.Connection.RemoteIpAddress,
            cancellationToken);

        return response is null || response.Data.Count == 0
            ? Results.NoContent()
            : WinGetJsonResult(response);
    }

    private static async Task<IResult> GetPackageManifestAsync(
        string packageIdentifier,
        HttpContext httpContext,
        WinGetPackageManifestService manifestService,
        CancellationToken cancellationToken)
    {
        if (!TryGetWinGetContext(httpContext, out var wgContext))
            return WinGetErrorResult(StatusCodes.Status404NotFound, "Source feed context is unavailable.");

        var versionFilter = httpContext.Request.Query["Version"].FirstOrDefault();
        var channelFilter = httpContext.Request.Query["Channel"].FirstOrDefault();
        var marketFilter = httpContext.Request.Query["Market"].FirstOrDefault();
        var requestBaseUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}";

        var response = await manifestService.GetPackageManifestAsync(
            wgContext.Feed,
            new PackageManifestQuery(
                packageIdentifier,
                wgContext.NegotiatedVersion,
                versionFilter,
                channelFilter,
                marketFilter,
                requestBaseUrl,
                httpContext.Connection.RemoteIpAddress),
            cancellationToken);

        return response is null
            ? WinGetErrorResult(StatusCodes.Status404NotFound, $"Package '{packageIdentifier}' was not found.")
            : WinGetJsonResult(response);
    }

    private static bool TryGetWinGetContext(HttpContext httpContext, out WinGetRequestContext context)
    {
        if (httpContext.Items.TryGetValue(WinGetAuthMiddleware.ContextItemKey, out var value) &&
            value is WinGetRequestContext wgContext)
        {
            context = wgContext;
            return true;
        }

        context = null!;
        return false;
    }

    private static IResult WinGetJsonResult<T>(T payload, int statusCode = StatusCodes.Status200OK)
    {
        var json = WinGetJsonSerializer.Serialize(payload);
        return Results.Text(json, "application/json; charset=utf-8", statusCode: statusCode);
    }

    private static IResult WinGetErrorResult(int statusCode, string message)
    {
        IReadOnlyList<WinGetError> errors = [new WinGetError(statusCode, message)];
        return WinGetJsonResult(errors, statusCode);
    }
}
