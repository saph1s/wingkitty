using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.Feeds;
using WingKitty.Core.Security;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;

namespace WingKitty.Api.Middleware;

public sealed record WinGetRequestContext(
    Feed Feed,
    WinGetApiVersion NegotiatedVersion);

/// <summary>
/// Authenticates and authorizes native <c>winget.exe</c> REST requests under <c>/s/{feedSlug}/...</c>
/// (supports <c>UrlToken</c> with <c>GraceUntil</c>, <c>HeaderToken</c> via <c>Windows-Package-Manager</c>,
/// <c>InternalPublic</c>, and CIDR allowlists). Always returns strict <see cref="WinGetError"/> JSON arrays.
/// </summary>
public sealed class WinGetAuthMiddleware(RequestDelegate next)
{
    public const string ContextItemKey = "WingKitty.WinGetRequestContext";

    private static readonly HybridCacheEntryOptions FeedLookupCacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(2),
        LocalCacheExpiration = TimeSpan.FromSeconds(30),
    };

    public async Task InvokeAsync(
        HttpContext context,
        AppDbContext db,
        FeedService feedService,
        FeedTokenService tokenService,
        HybridCache cache)
    {
        if (!context.Request.Path.StartsWithSegments("/s", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var requestedVersion = context.Request.Headers["Version"].FirstOrDefault();
        var negotiated = WinGetApiVersion.Negotiate(requestedVersion);
        context.Response.Headers["Version"] = negotiated.ToString();

        if (!TryParseWinGetRoute(context.Request.Path.Value, out var feedSlug, out var urlToken))
        {
            await WriteWinGetErrorAsync(context, StatusCodes.Status404NotFound, "Invalid WinGet source route.");
            return;
        }

        var normalizedSlug = feedSlug.ToLowerInvariant();
        // Check the compact catalog snapshot before per-feed HybridCache lookup so unauthenticated
        // requests with random nonexistent slugs cannot pollute cache memory with negative entries.
        if (!await feedService.FeedSlugExistsCachedAsync(normalizedSlug, context.RequestAborted))
        {
            await WriteWinGetErrorAsync(context, StatusCodes.Status404NotFound,
                $"Source feed '{feedSlug}' was not found.");
            return;
        }

        var feed = await cache.GetOrCreateAsync(
            $"wg:feed:{normalizedSlug}",
            normalizedSlug,
            async (slug, ct) => await db.Feeds.AsNoTracking().FirstOrDefaultAsync(f => f.Slug == slug, ct),
            FeedLookupCacheOptions,
            tags: [WingKittyCacheTags.Feed(normalizedSlug)],
            cancellationToken: context.RequestAborted);

        if (feed is null)
        {
            await WriteWinGetErrorAsync(context, StatusCodes.Status404NotFound,
                $"Source feed '{feedSlug}' was not found.");
            return;
        }

        if (feed.AllowedCidrs.Length > 0 && !IsIpAllowed(context.Connection.RemoteIpAddress, feed.AllowedCidrs))
        {
            await WriteWinGetErrorAsync(context, StatusCodes.Status403Forbidden,
                "Client IP address is not in the feed's allowed CIDR list.");
            return;
        }

        switch (feed.AuthMode)
        {
            case FeedAuthMode.InternalPublic:
                break;

            case FeedAuthMode.UrlToken:
            {
                if (string.IsNullOrWhiteSpace(urlToken) ||
                    !await tokenService.ValidateTokenAsync(feed.Id, urlToken, "feed:read", context.RequestAborted))
                {
                    await WriteWinGetErrorAsync(context, StatusCodes.Status401Unauthorized,
                        "Valid feed URL token is required.");
                    return;
                }

                break;
            }

            case FeedAuthMode.HeaderToken:
            {
                var headerToken = ExtractHeaderToken(context.Request.Headers);
                if (string.IsNullOrWhiteSpace(headerToken) ||
                    !await tokenService.ValidateTokenAsync(feed.Id, headerToken, "feed:read", context.RequestAborted))
                {
                    await WriteWinGetErrorAsync(context, StatusCodes.Status401Unauthorized,
                        "Valid Windows-Package-Manager token header is required.");
                    return;
                }

                break;
            }

            case FeedAuthMode.EntraId:
                await WriteWinGetErrorAsync(context, StatusCodes.Status401Unauthorized,
                    "Microsoft Entra ID authentication is not yet enabled on this server.");
                return;

            default:
                await WriteWinGetErrorAsync(context, StatusCodes.Status401Unauthorized,
                    "Unsupported feed authentication mode.");
                return;
        }

        context.Items[ContextItemKey] = new WinGetRequestContext(feed, negotiated);

        await next(context);
    }

    public static bool TryParseWinGetRoute(string? path, out string feedSlug, out string? urlToken)
    {
        feedSlug = string.Empty;
        urlToken = null;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Expected:
        // /s/{feedSlug}/api/...
        // /s/{feedSlug}/t/{token}/api/...
        if (segments.Length < 4 || !segments[0].Equals("s", StringComparison.OrdinalIgnoreCase))
            return false;

        feedSlug = segments[1];
        if (segments[2].Equals("api", StringComparison.OrdinalIgnoreCase))
            return true;

        if (segments.Length >= 6 &&
            segments[2].Equals("t", StringComparison.OrdinalIgnoreCase) &&
            segments[4].Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            urlToken = Uri.UnescapeDataString(segments[3]);
            return true;
        }

        return false;
    }

    public static bool IsIpAllowed(IPAddress? remoteIp, IReadOnlyList<string> allowedCidrs) =>
        CidrAllowlist.IsIpAllowed(remoteIp, allowedCidrs);

    private static string? ExtractHeaderToken(IHeaderDictionary headers)
    {
        var wpm = headers["Windows-Package-Manager"].FirstOrDefault()?.Trim();
        if (!string.IsNullOrWhiteSpace(wpm))
            return StripTokenPrefix(wpm);

        var auth = headers.Authorization.FirstOrDefault()?.Trim();
        if (!string.IsNullOrWhiteSpace(auth))
            return StripTokenPrefix(auth);

        return null;
    }

    private static string StripTokenPrefix(string value)
    {
        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return value[7..].Trim();

        if (value.StartsWith("token=", StringComparison.OrdinalIgnoreCase))
            return value[6..].Trim();

        return value;
    }

    public static async Task WriteWinGetErrorAsync(HttpContext context, int statusCode, string message)
    {
        if (!context.Response.Headers.ContainsKey("Version"))
        {
            var negotiated = WinGetApiVersion.Negotiate(context.Request.Headers["Version"].FirstOrDefault());
            context.Response.Headers["Version"] = negotiated.ToString();
        }

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        IReadOnlyList<WinGetError> errors = [new WinGetError(statusCode, message)];
        await context.Response.WriteAsync(WinGetJsonSerializer.Serialize(errors), context.RequestAborted);
    }
}
