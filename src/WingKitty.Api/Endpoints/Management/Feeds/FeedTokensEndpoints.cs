using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Feeds;

public sealed class FeedTokensEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/feeds/{feedSlug}/tokens")
            .WithTags("Feeds");

        group.MapGet("/", ListTokensAsync)
            .WithName("ListFeedTokens")
            .Produces<IReadOnlyList<FeedTokenDto>>(StatusCodes.Status200OK);

        group.MapPost("/", CreateTokenAsync)
            .WithName("CreateFeedToken")
            .Produces<IssuedFeedTokenResult>(StatusCodes.Status201Created);

        group.MapPost("/{tokenId:guid}/rotate", RotateTokenAsync)
            .WithName("RotateFeedToken")
            .Produces<RotatedFeedTokenResult>(StatusCodes.Status200OK);

        group.MapDelete("/{tokenId:guid}", RevokeTokenAsync)
            .WithName("RevokeFeedToken")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> ListTokensAsync(
        string feedSlug,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        FeedTokenService tokenService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedTokensManage, null, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await tokenService.ListTokensAsync(feed.Id, ct));
    }

    private static async Task<IResult> CreateTokenAsync(
        string feedSlug,
        CreateFeedTokenRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        FeedTokenService tokenService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedTokensManage, null, ct);
        if (denied is not null)
            return denied;

        var issued = await tokenService.CreateTokenAsync(
            feed.Id, request.Name, request.Scopes, request.ExpiresAt, userId, ct);
        return Results.Created($"/api/v1/feeds/{feed.Slug}/tokens/{issued.Token.Id}", issued);
    }

    internal readonly record struct FeedTokenServices(
        IRbacService Rbac,
        FeedService FeedService,
        FeedTokenService TokenService);

    private static async Task<IResult> RotateTokenAsync(
        string feedSlug,
        Guid tokenId,
        RotateFeedTokenRequest request,
        HttpContext httpContext,
        [AsParameters] FeedTokenServices services,
        CancellationToken ct)
    {
        var (rbac, feedService, tokenService) = services;
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedTokensManage, null, ct);
        if (denied is not null)
            return denied;

        var rotated = await tokenService.RotateTokenAsync(feed.Id, tokenId, request.GraceHours, userId, ct);
        return Results.Ok(rotated);
    }

    private static async Task<IResult> RevokeTokenAsync(
        string feedSlug,
        Guid tokenId,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        FeedTokenService tokenService,
        CancellationToken ct)
    {
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedTokensManage, null, ct);
        if (denied is not null)
            return denied;

        await tokenService.RevokeTokenAsync(feed.Id, tokenId, ct);
        return Results.NoContent();
    }
}
