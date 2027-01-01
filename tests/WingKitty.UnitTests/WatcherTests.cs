using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using WingKitty.Core;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Data.Enums;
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
        Assert.NotNull(evil);
        Assert.True(evil.Options.HasFlag(RegexOptions.NonBacktracking));
        Assert.False(WatcherRegexHelper.IsMatch(evil, new string('a', 50) + "!"));

        // Lookaround forces fallback to timeout-protected backtracking engine.
        var fallback = WatcherRegexHelper.Compile(@"^(?=a)(a|aa)+$");
        Assert.NotNull(fallback);
        Assert.False(fallback.Options.HasFlag(RegexOptions.NonBacktracking));
        Assert.Equal(WatcherRegexHelper.MatchTimeout, fallback.MatchTimeout);
        Assert.Throws<ArgumentException>(() =>
            WatcherRegexHelper.IsMatch(fallback, new string('a', 50) + "!"));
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

    [Fact]
    public void WatcherService_HasSameRepository_ChecksProviderOriginAndCoordinates()
    {
        Assert.True(WatcherService.HasSameRepository(
            UpstreamKind.GitHub,
            "https://github.com/Contoso/App",
            "https://github.com/contoso/app.git"));
        Assert.False(WatcherService.HasSameRepository(
            UpstreamKind.GitHub,
            "https://github.com/contoso/app",
            "https://github.com/contoso/other"));
        Assert.False(WatcherService.HasSameRepository(
            UpstreamKind.GitHub,
            "https://github.com/contoso/app",
            "http://github.com/contoso/app"));

        Assert.True(WatcherService.HasSameRepository(
            UpstreamKind.GitLab,
            "https://gitlab.corp.local/group/app",
            "https://gitlab.corp.local/group/app/-/releases"));
        Assert.False(WatcherService.HasSameRepository(
            UpstreamKind.GitLab,
            "https://gitlab.corp.local/group/app",
            "https://gitlab.corp.local/group/other"));
        Assert.False(WatcherService.HasSameRepository(
            UpstreamKind.GitLab,
            "https://gitlab.corp.local/group/app",
            "https://gitlab.corp.local/api/v4/projects/99/releases"));
    }

    [Fact]
    public void ReleaseProviders_RejectTraversalAndAvoidDoubleEncoding()
    {
        Assert.Throws<ArgumentException>(() =>
            GitLabReleaseProvider.BuildApiUri("https://gitlab.corp.local/api/v4/projects/group%2F..%2Fsecret/releases", 5));
        Assert.Throws<ArgumentException>(() =>
            GitLabReleaseProvider.BuildApiUri("https://gitlab.corp.local/api/v4/projects/..", 5));
        Assert.Throws<ArgumentException>(() =>
            GitLabReleaseProvider.BuildApiUri("https://gitlab.corp.local/api/v4/projects/a%00b", 5));
        Assert.Throws<ArgumentException>(() =>
            GitLabReleaseProvider.BuildApiUri("https://gitlab.corp.local/api/v4/projects/group%5Capp", 5));
        Assert.Throws<ArgumentException>(() =>
            GitHubReleaseProvider.BuildApiUri("https://github.com/owner/..%2Fother", 5));

        var glApiEncoded = GitLabReleaseProvider.BuildApiUri(
            "https://gitlab.corp.local/api/v4/projects/group%2Fmy%20app/releases", 5);
        Assert.Equal(
            "https://gitlab.corp.local/api/v4/projects/group%2Fmy%20app/releases?per_page=5",
            glApiEncoded.AbsoluteUri);

        var glBrowserEncoded = GitLabReleaseProvider.BuildApiUri(
            "https://gitlab.corp.local/group/my%20app", 5);
        Assert.Equal(
            "https://gitlab.corp.local/api/v4/projects/group%2Fmy%20app/releases?per_page=5",
            glBrowserEncoded.AbsoluteUri);

        var ghEncoded = GitHubReleaseProvider.BuildApiUri("https://github.com/my%20org/my%20repo", 10);
        Assert.Equal(
            "https://api.github.com/repos/my%20org/my%20repo/releases?per_page=10",
            ghEncoded.AbsoluteUri);
    }

    [Fact]
    public void ReleaseProviders_FilterNonHttpAssetUrlsAndTrackGitHubApiUrl()
    {
        const string ghJson = """
                              [
                                {
                                  "tag_name": "v1.0.0",
                                  "assets": [
                                    {
                                      "name": "evil.exe",
                                      "browser_download_url": "javascript:alert(1)"
                                    },
                                    {
                                      "name": "local.msi",
                                      "browser_download_url": "file:///etc/passwd"
                                    },
                                    {
                                      "name": "good.msi",
                                      "browser_download_url": "https://github.com/contoso/app/releases/download/v1.0.0/good.msi",
                                      "url": "https://api.github.com/repos/contoso/app/releases/assets/42"
                                    }
                                  ]
                                }
                              ]
                              """;

        var ghParsed = GitHubReleaseProvider.ParseReleasesJson(ghJson);
        Assert.Single(ghParsed[0].Assets);
        Assert.Equal("good.msi", ghParsed[0].Assets[0].Name);
        Assert.Equal(
            "https://api.github.com/repos/contoso/app/releases/assets/42",
            ghParsed[0].Assets[0].ApiUrl);

        const string glJson = """
                              [
                                {
                                  "tag_name": "v1.0.0",
                                  "assets": {
                                    "links": [
                                      {
                                        "name": "bad.exe",
                                        "direct_asset_url": "ftp://gitlab.corp.local/bad.exe"
                                      },
                                      {
                                        "name": "good.exe",
                                        "direct_asset_url": "https://gitlab.corp.local/org/tool/-/releases/v1.0.0/downloads/good.exe"
                                      }
                                    ]
                                  }
                                }
                              ]
                              """;

        var glParsed = GitLabReleaseProvider.ParseReleasesJson(glJson);
        Assert.Single(glParsed[0].Assets);
        Assert.Equal("good.exe", glParsed[0].Assets[0].Name);
    }

    [Fact]
    public void ReleaseProviderHelpers_RejectsCrLfAndRequiresHttpsForTokens()
    {
        Assert.Throws<ArgumentException>(() => ReleaseProviderHelpers.ValidateHeaderToken("tok\r\nX-Evil: 1"));
        Assert.Throws<ArgumentException>(() => ReleaseProviderHelpers.ValidateHeaderToken("tok\n"));
        Assert.Throws<ArgumentException>(() => ReleaseProviderHelpers.ValidateHeaderToken("tok\0"));
        Assert.Equal("valid-token", ReleaseProviderHelpers.ValidateHeaderToken("  valid-token  "));

        Assert.Throws<InvalidOperationException>(() =>
            ReleaseProviderHelpers.EnsureHttpsForToken(new Uri("http://github.com/a/b"), "GitHub"));

        Assert.False(WatcherService.ShouldAttachSecretToAsset(
            new Uri("http://github.com/contoso/app"),
            new Uri("http://github.com/contoso/app/releases/download/v1/a.msi"),
            UpstreamKind.GitHub));
        Assert.True(WatcherService.ShouldAttachSecretToAsset(
            new Uri("https://github.com/contoso/app"),
            new Uri("https://api.github.com/repos/contoso/app/releases/assets/1"),
            UpstreamKind.GitHub));
        Assert.False(WatcherService.ShouldAttachSecretToAsset(
            new Uri("https://github.com/contoso/app"),
            new Uri("https://cdn.example.com/a.msi"),
            UpstreamKind.GitHub));

        Assert.True(WatcherService.ShouldAttachSecretToAsset(
            new Uri("https://gitlab.corp.local/org/tool"),
            new Uri("https://gitlab.corp.local/org/tool/-/releases/v1.0/downloads/tool.msi"),
            UpstreamKind.GitLab));
        Assert.True(WatcherService.ShouldAttachSecretToAsset(
            new Uri("https://gitlab.corp.local/org/tool"),
            new Uri("https://gitlab.corp.local/api/v4/projects/org%2Ftool/packages/generic/tool/1.0/tool.msi"),
            UpstreamKind.GitLab));
        Assert.False(WatcherService.ShouldAttachSecretToAsset(
            new Uri("https://gitlab.corp.local/org/tool"),
            new Uri("https://gitlab.corp.local/api/v4/user"),
            UpstreamKind.GitLab));
        Assert.False(WatcherService.ShouldAttachSecretToAsset(
            new Uri("https://gitlab.corp.local/org/tool"),
            new Uri("https://gitlab.corp.local/org/other/-/releases/v1.0/downloads/tool.msi"),
            UpstreamKind.GitLab));
    }

    [Fact]
    public async Task AddWingKittyCore_RegistersQuartz4JobsWithMeasureIntervalFromCompletion()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WingKitty:Database:ConnectionString"] = "Host=localhost;Database=wingkitty_test",
                ["WingKitty:Network:AirGap"] = "true",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWingKittyCore(config, persistDataProtectionKeys: false, enableBackgroundJobs: true);

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<ISchedulerFactory>();
        var scheduler = await factory.GetScheduler(TestContext.Current.CancellationToken);

        var expectedTriggers = new[]
        {
            new TriggerKey("ExpiredUploadCleanup-trigger", "Storage"),
            new TriggerKey("AuditCheckpoint-trigger", "Security"),
            new TriggerKey("UpstreamIndexSync-trigger", "Upstream"),
            new TriggerKey("ReleaseWatcherPoll-trigger", "Upstream"),
            new TriggerKey("LinkHealthCheck-trigger", "Upstream"),
        };

        foreach (var key in expectedTriggers)
        {
            var trigger = await scheduler.GetTrigger(key, TestContext.Current.CancellationToken);
            var simple = Assert.IsAssignableFrom<ISimpleTrigger>(trigger);
            Assert.True(simple.MeasureIntervalFromCompletion);
        }

        await scheduler.Shutdown(waitForJobsToComplete: false, TestContext.Current.CancellationToken);
    }
}
