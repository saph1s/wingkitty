using WingKitty.Protocol.Versioning;
using Xunit;

namespace WingKitty.UnitTests.Protocol;

public sealed class WinGetVersionTests
{
    [Theory]
    [InlineData("1.0.0", "2.0.0", -1)]
    [InlineData("1.2.3", "1.2.3", 0)]
    [InlineData("1.2.0", "1.2", 0)]
    [InlineData("v1.2.3", "1.2.3", 0)]
    [InlineData("1.10.0", "1.2.0", 1)]
    [InlineData("1.0.0-alpha", "1.0.0-beta", -1)]
    [InlineData("1.0.0-rc1", "1.0.0", -1)]
    [InlineData("2026.01.15", "2026.02.01", -1)]
    [InlineData("1.2.3.4", "1.2.3.10", -1)]
    [InlineData("unknown", "0.0.1", -1)]
    [InlineData("latest", "9999.0.0", 1)]
    public void Compare_FollowsWinGetOrdering(string left, string right, int expectedSign)
    {
        var cmp = WinGetVersionComparer.Instance.Compare(left, right);
        Assert.Equal(expectedSign, Math.Sign(cmp));
    }

    [Fact]
    public void NormalizedSortKey_MatchesComparerOrder()
    {
        string[] unsorted =
            ["1.10.0", "1.2.0", "1.2.0-alpha", "1.2.0.1", "1.0.0-alpha", "1.0.0", "v1.2.1", "unknown", "latest"];

        var byComparer = unsorted.OrderBy(v => v, WinGetVersionComparer.Instance).ToArray();
        var bySortKey = unsorted.OrderBy(WinGetVersionComparer.Normalize, StringComparer.Ordinal).ToArray();

        Assert.Equal(byComparer, bySortKey);
        Assert.Equal(WinGetVersionComparer.Normalize("1.2"), WinGetVersionComparer.Normalize("1.2.0"));
        Assert.True(
            string.CompareOrdinal(
                WinGetVersionComparer.Normalize("1.2.0-alpha"),
                WinGetVersionComparer.Normalize("1.2")) < 0);
    }

    [Fact]
    public void NormalizedSortKey_IsBoundedTo256Chars_ForLongVersions()
    {
        var longVersion = string.Join('.', Enumerable.Range(1, 20));
        var normalized = WinGetVersionComparer.Normalize(longVersion);
        Assert.True(normalized.Length <= 256, $"Expected <= 256 chars, got {normalized.Length}");
    }
}
