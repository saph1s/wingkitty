using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Features.WinGetSearch;

internal sealed record ResolvedTargetFeed(Guid Id, string Slug, string[] AllowedCidrs);

internal static class WinGetFeedTargets
{
    public static async Task<List<ResolvedTargetFeed>> ResolveTargetFeedsAsync(
        AppDbContext db,
        Feed feed,
        CancellationToken cancellationToken)
    {
        if (feed.FeedType != FeedType.Virtual)
            return [new ResolvedTargetFeed(feed.Id, feed.Slug, feed.AllowedCidrs)];

        return await db.VirtualFeedMembers
            .AsNoTracking()
            .Where(m => m.VirtualFeedId == feed.Id)
            .OrderBy(m => m.Priority)
            .Select(m => new ResolvedTargetFeed(m.TargetFeedId, m.TargetFeed.Slug, m.TargetFeed.AllowedCidrs))
            .ToListAsync(cancellationToken);
    }
}
