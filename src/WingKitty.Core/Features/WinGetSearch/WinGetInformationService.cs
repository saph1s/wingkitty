using Microsoft.Extensions.Caching.Hybrid;
using WingKitty.Core.Caching;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;

namespace WingKitty.Core.Features.WinGetSearch;

public sealed class WinGetInformationService(HybridCache cache)
{
    private static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(10),
        LocalCacheExpiration = TimeSpan.FromMinutes(2),
    };

    public async Task<InformationResponse> GetInformationAsync(
        Feed feed,
        WinGetApiVersion negotiatedVersion,
        CancellationToken cancellationToken = default)
    {
        var cacheKey = $"wg:info:{feed.Slug}:{negotiatedVersion}";
        return await cache.GetOrCreateAsync(
            cacheKey,
            (feed.Slug, feed.AuthMode, negotiatedVersion),
            static (state, _) =>
            {
                var auth = state.AuthMode == FeedAuthMode.EntraId
                    ? new SourceAuthentication { AuthenticationType = "microsoftEntraId" }
                    : new SourceAuthentication { AuthenticationType = "none" };

                var info = new SourceInformation
                {
                    SourceIdentifier = $"WingKitty.{state.Slug}",
                    ServerSupportedVersions = WinGetApiVersion.SupportedVersionStrings,
                    Authentication = auth,
                };

                var downgraded = ManifestVersionDowngrader.DowngradeInformation(info, state.negotiatedVersion);
                return ValueTask.FromResult(new InformationResponse { Data = downgraded });
            },
            CacheOptions,
            tags: [WingKittyCacheTags.Feed(feed.Slug)],
            cancellationToken: cancellationToken);
    }
}
