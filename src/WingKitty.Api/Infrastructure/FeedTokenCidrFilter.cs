using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Features.Uploads;
using WingKitty.Core.Security;

namespace WingKitty.Api.Infrastructure;

/// <summary>
/// Identifies a feed whose <c>AllowedCidrs</c> allowlist should be enforced by
/// <see cref="FeedTokenCidrEndpointFilter"/>.
/// </summary>
public readonly record struct FeedCidrTarget(
    string? FeedSlug = null,
    Guid? FeedId = null,
    Guid? UploadSessionId = null,
    string? DeniedMessage = null)
{
    public static FeedCidrTarget BySlug(string? slug, string? deniedMessage = null) =>
        new(FeedSlug: slug, DeniedMessage: deniedMessage);

    public static FeedCidrTarget ById(Guid? feedId, string? deniedMessage = null) =>
        new(FeedId: feedId, DeniedMessage: deniedMessage);

    public static FeedCidrTarget ByUploadSession(Guid? uploadId, string? deniedMessage = null) =>
        new(UploadSessionId: uploadId, DeniedMessage: deniedMessage);
}

/// <summary>
/// Minimal API <see cref="IEndpointFilter"/> that enforces feed <c>AllowedCidrs</c> allowlists on
/// requests authenticating via scoped <c>FeedToken</c> credentials (without a user session).
/// </summary>
public sealed class FeedTokenCidrEndpointFilter(
    Func<EndpointFilterInvocationContext, IEnumerable<FeedCidrTarget>> targetResolver)
    : IEndpointFilter
{
    private const string DefaultDeniedMessage = "Client IP address is not in the feed's allowed CIDR list.";

    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var httpContext = context.HttpContext;
        if (httpContext.User.GetUserId().HasValue ||
            string.IsNullOrWhiteSpace(EndpointAuth.TryExtractFeedToken(httpContext)))
        {
            return await next(context);
        }

        var feedService = httpContext.RequestServices.GetRequiredService<FeedService>();
        var remoteIp = httpContext.Connection.RemoteIpAddress;
        var ct = httpContext.RequestAborted;

        foreach (var target in targetResolver(context))
        {
            var allowedCidrs = await ResolveAllowedCidrsAsync(httpContext, feedService, target, ct);
            if (allowedCidrs is { Length: > 0 } && !CidrAllowlist.IsIpAllowed(remoteIp, allowedCidrs))
                return ApiErrorResults.Forbidden(target.DeniedMessage ?? DefaultDeniedMessage, httpContext);
        }

        return await next(context);
    }

    private static async Task<string[]?> ResolveAllowedCidrsAsync(
        HttpContext httpContext,
        FeedService feedService,
        FeedCidrTarget target,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(target.FeedSlug))
            return await feedService.GetAllowedCidrsBySlugAsync(target.FeedSlug, ct);

        if (target.FeedId is { } feedId && feedId != Guid.Empty)
            return await feedService.GetAllowedCidrsByIdAsync(feedId, ct);

        if (target.UploadSessionId is { } uploadId && uploadId != Guid.Empty)
        {
            var uploadService = httpContext.RequestServices.GetRequiredService<UploadService>();
            var sessionFeedId = await uploadService.FindSessionFeedIdAsync(uploadId, ct);
            if (sessionFeedId.HasValue)
                return await feedService.GetAllowedCidrsByIdAsync(sessionFeedId.Value, ct);
        }

        return null;
    }
}

public static class FeedTokenCidrEndpointExtensions
{
    /// <summary>
    /// Attaches <see cref="FeedTokenCidrEndpointFilter"/> to an endpoint or route group.
    /// Defaults to resolving <c>{feedSlug}</c> from the request's route values when no custom
    /// <paramref name="targetResolver"/> is supplied.
    /// </summary>
    public static TBuilder RequireFeedTokenCidr<TBuilder>(
        this TBuilder builder,
        Func<EndpointFilterInvocationContext, IEnumerable<FeedCidrTarget>>? targetResolver = null)
        where TBuilder : IEndpointConventionBuilder
    {
        var resolver = targetResolver ?? ResolveRouteFeedSlug;
        return builder.AddEndpointFilter(new FeedTokenCidrEndpointFilter(resolver));
    }

    private static IEnumerable<FeedCidrTarget> ResolveRouteFeedSlug(EndpointFilterInvocationContext context)
    {
        var slug = context.HttpContext.GetRouteValue("feedSlug")?.ToString();
        return string.IsNullOrWhiteSpace(slug) ? [] : [FeedCidrTarget.BySlug(slug)];
    }
}
