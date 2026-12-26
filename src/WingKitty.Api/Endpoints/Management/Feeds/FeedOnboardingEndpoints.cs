using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Feeds;

public sealed class FeedOnboardingEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/feeds/{feedSlug}/onboarding", GenerateOnboardingAsync)
            .WithTags("Feeds")
            .WithName("GenerateFeedOnboarding")
            .Produces<GpoOnboardingResult>(StatusCodes.Status200OK);
    }

    private static async Task<IResult> GenerateOnboardingAsync(
        string feedSlug,
        OnboardingExportRequest? request,
        HttpContext httpContext,
        IRbacService rbac,
        FeedService feedService,
        GpoOnboardingService onboardingService,
        CancellationToken ct)
    {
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

        var requestBaseUrl = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}";
        var result = onboardingService.Generate(
            feed,
            request?.RawToken,
            request?.ExplicitSource ?? false,
            requestBaseUrl);

        return Results.Ok(result);
    }
}
