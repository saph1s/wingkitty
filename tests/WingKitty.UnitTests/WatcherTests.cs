using WingKitty.Core.Data.Entities;
using WingKitty.Core.Features.Watchers;
using Xunit;

namespace WingKitty.UnitTests;

public sealed class WatcherTests
{
    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("V2.0.0-beta1", "2.0.0-beta1")]
    [InlineData("2026.12.01", "2026.12.01")]
    [InlineData("version-1.0", "version-1.0")]
    public void NormalizeReleaseVersion_StripsLeadingVOnlyBeforeDigit(string tag, string expected) =>
        Assert.Equal(expected, WatcherRegexHelper.NormalizeReleaseVersion(tag));

    [Fact]
    public void WatcherRegexHelper_MatchesPatternOrDefaultExtensionsAndGuardsReDoS()
    {
        var compiled = WatcherRegexHelper.Compile(@"x64\.msi$");
        Assert.True(WatcherRegexHelper.IsMatch(compiled, "Contoso-1.2-x64.msi"));
        Assert.False(WatcherRegexHelper.IsMatch(compiled, "Contoso-1.2-x86.msi"));

        Assert.True(WatcherRegexHelper.IsMatch(null, "setup.exe"));
        Assert.True(WatcherRegexHelper.IsMatch(null, "bundle.msixbundle"));
        Assert.False(WatcherRegexHelper.IsMatch(null, "checksums.txt"));

        Assert.Throws<ArgumentException>(() => WatcherRegexHelper.Compile("[unclosed"));

        var evil = WatcherRegexHelper.Compile(@"^(a|aa)+$");
        Assert.Throws<ArgumentException>(() =>
            WatcherRegexHelper.IsMatch(evil, new string('a', 50) + "!"));
    }

    [Theory]
    [InlineData("https://github.com/contoso/app", "https://api.github.com/repos/contoso/app/releases?per_page=10")]
    [InlineData("https://github.com/contoso/app.git", "https://api.github.com/repos/contoso/app/releases?per_page=10")]
    [InlineData("https://ghe.corp.local/org/tool", "https://ghe.corp.local/api/v3/repos/org/tool/releases?per_page=10")]
    [InlineData("https://ghe.corp.local/api/v3/repos/org/tool/releases", "https://ghe.corp.local/api/v3/repos/org/tool/releases?per_page=10")]
    public void GitHubReleaseProvider_BuildApiUri_SupportsCloudAndEnterprise(string source, string expected) =>
        Assert.Equal(expected, GitHubReleaseProvider.BuildApiUri(source, 10).AbsoluteUri);

    [Theory]
    [InlineData(
        "https://gitlab.corp.local/group/sub/app",
        "https://gitlab.corp.local/api/v4/projects/group%2Fsub%2Fapp/releases?per_page=5")]
    [InlineData(
        "https://gitlab.corp.local/group/app/-/releases",
        "https://gitlab.corp.local/api/v4/projects/group%2Fapp/releases?per_page=5")]
    [InlineData(
        "https://gitlab.corp.local/api/v4/projects/42/releases",
        "https://gitlab.corp.local/api/v4/projects/42/releases?per_page=5")]
    [InlineData(
        "https://corp.local/gitlab/api/v4/projects/42/releases",
        "https://corp.local/gitlab/api/v4/projects/42/releases?per_page=5")]
    public void GitLabReleaseProvider_BuildApiUri_SupportsSelfHostedAndEncodedPaths(string source, string expected) =>
        Assert.Equal(expected, GitLabReleaseProvider.BuildApiUri(source, 5).AbsoluteUri);

    [Fact]
    public void GitHubReleaseProvider_ParseReleasesJson_SkipsDraftsAndParsesAssets()
    {
        const string json = """
                            [
                              { "tag_name": "v2.0.0-draft", "draft": true, "prerelease": false, "assets": [] },
                              {
                                "tag_name": "v1.4.2",
                                "name": "Release 1.4.2",
                                "draft": false,
                                "prerelease": false,
                                "published_at": "2026-12-01T12:00:00Z",
                                "assets": [
                                  {
                                    "name": "Contoso-x64.msi",
                                    "browser_download_url": "https://github.com/contoso/app/releases/download/v1.4.2/Contoso-x64.msi",
                                    "size": 12345,
                                    "content_type": "application/x-msi"
                                  }
                                ]
                              }
                            ]
                            """;

        var parsed = GitHubReleaseProvider.ParseReleasesJson(json);
        Assert.Single(parsed);
        Assert.Equal("1.4.2", parsed[0].NormalizedVersion);
        Assert.False(parsed[0].IsPrerelease);
        Assert.Single(parsed[0].Assets);
        Assert.Equal("Contoso-x64.msi", parsed[0].Assets[0].Name);
        Assert.Equal(12345, parsed[0].Assets[0].SizeBytes);
    }

    [Fact]
    public void GitLabReleaseProvider_ParseReleasesJson_ExtractsDirectAssetLinks()
    {
        const string json = """
                            [
                              {
                                "tag_name": "v3.1.0",
                                "name": "v3.1.0",
                                "upcoming_release": false,
                                "released_at": "2026-12-10T09:30:00Z",
                                "assets": {
                                  "links": [
                                    {
                                      "name": "Tool-x64.exe",
                                      "direct_asset_url": "https://gitlab.corp.local/org/tool/-/releases/v3.1.0/downloads/Tool-x64.exe",
                                      "url": "https://gitlab.corp.local/fallback"
                                    }
                                  ]
                                }
                              }
                            ]
                            """;

        var parsed = GitLabReleaseProvider.ParseReleasesJson(json);
        Assert.Single(parsed);
        Assert.Equal("3.1.0", parsed[0].NormalizedVersion);
        Assert.Single(parsed[0].Assets);
        Assert.Equal("https://gitlab.corp.local/org/tool/-/releases/v3.1.0/downloads/Tool-x64.exe",
            parsed[0].Assets[0].DownloadUrl);
    }

    [Fact]
    public void WatcherService_IsDue_EvaluatesCronScheduleCorrectly()
    {
        var baseTime = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var watcher = new UpstreamWatcher
        {
            SourceUrl = "https://github.com/contoso/app",
            CronExpression = "0 0 * * * ?", // hourly
            Enabled = true,
            LastCheckedAt = null,
        };

        Assert.True(WatcherService.IsDue(watcher, baseTime));

        watcher.LastCheckedAt = baseTime;
        Assert.False(WatcherService.IsDue(watcher, baseTime.AddMinutes(30)));
        Assert.True(WatcherService.IsDue(watcher, baseTime.AddHours(1)));

        watcher.Enabled = false;
        Assert.False(WatcherService.IsDue(watcher, baseTime.AddHours(5)));
    }

    [Fact]
    public void GitLabReleaseProvider_PrefersUrlFileNameWhenLinkLabelLacksExtension()
    {
        const string json = """
                            [
                              {
                                "tag_name": "v1.0.0",
                                "assets": {
                                  "links": [
                                    {
                                      "name": "Windows x64 Installer",
                                      "direct_asset_url": "https://gitlab.corp.local/org/tool/-/releases/v1.0.0/downloads/Tool-x64.msi"
                                    }
                                  ]
                                }
                              }
                            ]
                            """;

        var parsed = GitLabReleaseProvider.ParseReleasesJson(json);
        Assert.Equal("Tool-x64.msi", parsed[0].Assets[0].Name);
    }

    [Fact]
    public void WatcherService_HasSameOrigin_ChecksSchemeHostAndPort()
    {
        Assert.True(WatcherService.HasSameOrigin("https://github.com/a/b", "https://github.com/c/d"));
        Assert.Throws<ArgumentException>(() =>
            GitHubReleaseProvider.BuildApiUri("https://ghe.corp.local/api/v3/repos", 10));
        Assert.Throws<ArgumentException>(() =>
            GitHubReleaseProvider.BuildApiUri("https://ghe.corp.local/api/v3/repos/owner", 10));
        Assert.Throws<ArgumentException>(() =>
            GitHubReleaseProvider.BuildApiUri("https://ghe.corp.local/api/v3/repos/owner/.git", 10));
        Assert.Throws<ArgumentException>(() =>
            GitHubReleaseProvider.BuildApiUri("https://github.com/owner/.git", 10));
        Assert.False(WatcherService.HasSameOrigin("https://github.com/a/b", "http://github.com/a/b"));
        Assert.False(WatcherService.HasSameOrigin("https://corp.local:443/a/b", "https://corp.local:8443/a/b"));
    }
}
