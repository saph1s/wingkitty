namespace WingKitty.Core.Caching;

public static class WingKittyCacheTags
{
    public const string FeedsCatalog = "feeds:catalog";

    public static string Feed(string feedSlug) => $"feed:{feedSlug.Trim().ToLowerInvariant()}";

    public static string FeedId(Guid feedId) => $"feed-id:{feedId:N}";

    public static string Package(string feedSlug, string packageIdentifier) =>
        $"pkg:{feedSlug.Trim().ToLowerInvariant()}:{packageIdentifier.Trim().ToLowerInvariant()}";
}
