using System.Globalization;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Notifications;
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
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedTokensManage, null, ct);
        if (denied is not null)
            return denied;

        var issued = await tokenService.CreateTokenAsync(
            feed.Id, request.Name, request.Scopes, request.ExpiresAt, userId, ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext, "feed.token_created", "FeedToken", $"{feed.Slug}/{issued.Token.Id}",
            new { issued.Token.Name, issued.Token.Prefix, issued.Token.Scopes }, ct: ct);

        return Results.Created($"/api/v1/feeds/{feed.Slug}/tokens/{issued.Token.Id}", issued);
    }

    private static async Task<IResult> RotateTokenAsync(
        string feedSlug,
        Guid tokenId,
        RotateFeedTokenRequest request,
        HttpContext httpContext,
        FeedTokenService tokenService,
        CancellationToken ct)
    {
        var rbac = httpContext.RequestServices.GetRequiredService<IRbacService>();
        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (userId, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedTokensManage, null, ct);
        if (denied is not null)
            return denied;

        var rotated = await tokenService.RotateTokenAsync(feed.Id, tokenId, request.GraceHours, userId, ct);
        await EndpointAuth.RecordAuditAsync(
            httpContext, "feed.token_rotated", "FeedToken", $"{feed.Slug}/{tokenId}",
            new { request.GraceHours, newTokenPrefix = rotated.NewToken.Prefix }, ct: ct);
        await EndpointAuth.DispatchNotificationAsync(
            httpContext,
            NotificationEventTypes.FeedTokenRotated,
            $"Feed token rotated on {feed.Slug}",
            $"Token '{rotated.NewToken.Name}' rotated with {request.GraceHours}h grace period.",
            feed.Id,
            new Dictionary<string, string>
            {
                ["Feed"] = feed.Slug,
                ["TokenName"] = rotated.NewToken.Name,
                ["GraceHours"] = request.GraceHours.ToString(CultureInfo.InvariantCulture),
            },
            ct);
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
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        var feed = await feedService.FindBySlugAsync(feedSlug, ct);
        if (feed is null)
            return ApiErrorResults.NotFound($"Feed '{feedSlug}' was not found.", httpContext);

        var (_, denied) = await EndpointAuth.RequireFeedPermissionAsync(
            httpContext, rbac, feed, Permissions.FeedTokensManage, null, ct);
        if (denied is not null)
            return denied;

        await tokenService.RevokeTokenAsync(feed.Id, tokenId, ct);
        await EndpointAuth.RecordAuditAsync(
            httpContext, "feed.token_revoked", "FeedToken", $"{feed.Slug}/{tokenId}", ct: ct);
        return Results.NoContent();
    }
}
