namespace WingKitty.Protocol.Versioning;

/// <summary>
/// String comparer implementing WinGet's native version ordering rules.
/// </summary>
public sealed class WinGetVersionComparer : IComparer<string>, IEqualityComparer<string>
{
    public static WinGetVersionComparer Instance { get; } = new();

    private WinGetVersionComparer()
    {
    }

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
            return 0;

        if (string.IsNullOrWhiteSpace(x))
            return string.IsNullOrWhiteSpace(y) ? 0 : -1;

        if (string.IsNullOrWhiteSpace(y))
            return 1;

        return new WinGetVersion(x).CompareTo(new WinGetVersion(y));
    }

    public bool Equals(string? x, string? y) => Compare(x, y) == 0;

    public int GetHashCode(string obj) => new WinGetVersion(obj).GetHashCode();

    public static string Normalize(string version) => new WinGetVersion(version).ToNormalizedSortKey();
}
