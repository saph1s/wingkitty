using System.Security.Cryptography;
using System.Text;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.GitOps;
using WingKitty.Protocol.Yaml;
using Xunit;

namespace WingKitty.UnitTests;

public sealed class GitOpsTests
{
    [Fact]
    public void VerifySignature_ValidatesGitHubHmacSha256AndGitLabToken()
    {
        const string secret = "super-secret-webhook-key";
        var bodyBytes = Encoding.UTF8.GetBytes("""{"ref":"refs/heads/main","after":"abc123"}""");
        var hmac = Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bodyBytes));

        Assert.True(GitOpsWebhookVerifier.VerifySignature(
            UpstreamKind.GitHub, secret, bodyBytes, $"sha256={hmac}", null));
        Assert.False(GitOpsWebhookVerifier.VerifySignature(
            UpstreamKind.GitHub, secret, bodyBytes, "sha256=" + new string('0', 64), null));
        Assert.False(GitOpsWebhookVerifier.VerifySignature(
            UpstreamKind.GitHub, secret, bodyBytes, $"sha256= {hmac}", null));
        Assert.False(GitOpsWebhookVerifier.VerifySignature(
            UpstreamKind.GitHub, secret, bodyBytes, "invalid", null));

        Assert.True(GitOpsWebhookVerifier.VerifySignature(
            UpstreamKind.GitLab, secret, bodyBytes, null, secret));
        Assert.False(GitOpsWebhookVerifier.VerifySignature(
            UpstreamKind.GitLab, secret, bodyBytes, null, "wrong"));
    }

    [Fact]
    public void IsPushEvent_FiltersNonPushWebhookEvents()
    {
        Assert.True(GitOpsWebhookVerifier.IsPushEvent(UpstreamKind.GitHub, "push", null));
        Assert.False(GitOpsWebhookVerifier.IsPushEvent(UpstreamKind.GitHub, "ping", null));
        Assert.False(GitOpsWebhookVerifier.IsPushEvent(UpstreamKind.GitHub, null, null));
        Assert.False(GitOpsWebhookVerifier.IsPushEvent(UpstreamKind.GitHub, "   ", null));
        Assert.True(GitOpsWebhookVerifier.IsPushEvent(UpstreamKind.GitLab, null, "Push Hook"));
        Assert.False(GitOpsWebhookVerifier.IsPushEvent(UpstreamKind.GitLab, null, "Tag Push Hook"));
        Assert.False(GitOpsWebhookVerifier.IsPushEvent(UpstreamKind.GitLab, null, null));
        Assert.False(GitOpsWebhookVerifier.IsPushEvent(UpstreamKind.GitLab, null, ""));
    }

    [Fact]
    public void ParsePushPayload_ExtractsBranchCommitAndSafeYamlPaths()
    {
        var body = Encoding.UTF8.GetBytes("""
                                          {
                                            "ref": "refs/heads/release",
                                            "after": "deadbeef",
                                            "commits": [
                                              {
                                                "added": ["manifests/c/Contoso/App/1.0/Contoso.App.yaml", "README.md", "manifests/app..1.0.yaml"],
                                                "modified": ["../evil.yaml", "manifests/c/Contoso/App/1.0/Contoso.App.installer.yml"]
                                              }
                                            ]
                                          }
                                          """);

        var payload = GitOpsWebhookVerifier.ParsePushPayload(body);

        Assert.Equal("release", payload.Branch);
        Assert.Equal("deadbeef", payload.CommitSha);
        Assert.Equal(
            [
                "manifests/app..1.0.yaml",
                "manifests/c/Contoso/App/1.0/Contoso.App.installer.yml",
                "manifests/c/Contoso/App/1.0/Contoso.App.yaml",
            ],
            payload.ChangedYamlPaths);

        Assert.Throws<ArgumentException>(() =>
            GitOpsWebhookVerifier.ParsePushPayload("{invalid json"u8.ToArray()));
        Assert.Throws<ArgumentException>(() =>
            GitOpsWebhookVerifier.ParsePushPayload("[]"u8.ToArray()));
    }

    [Theory]
    [InlineData("manifests/", "manifests")]
    [InlineData("/apps/winget/", "apps/winget")]
    [InlineData("", "")]
    public void NormalizeManifestsPath_NormalizesValidPaths(string input, string expected) =>
        Assert.Equal(expected, GitOpsSyncService.NormalizeManifestsPath(input));

    [Theory]
    [InlineData("../manifests")]
    [InlineData("manifests/../secret")]
    public void NormalizeManifestsPath_RejectsTraversal(string input) =>
        Assert.Throws<ArgumentException>(() => GitOpsSyncService.NormalizeManifestsPath(input));

    [Theory]
    [InlineData("main")]
    [InlineData("release/v1")]
    [InlineData("feature/win-1.2")]
    public void ValidateBranch_AcceptsSafeBranchNames(string branch) =>
        GitOpsSyncService.ValidateBranch(branch);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../main")]
    [InlineData("feature/../main")]
    [InlineData("./main")]
    [InlineData("/main")]
    [InlineData("main/")]
    [InlineData("feature//main")]
    [InlineData("feature\\main")]
    [InlineData("main?ref=x")]
    [InlineData("main#frag")]
    [InlineData("main\0")]
    [InlineData("main\n")]
    public void ValidateBranch_RejectsTraversalAndUnsafeCharacters(string branch)
    {
        Assert.Throws<ArgumentException>(() => GitOpsSyncService.ValidateBranch(branch));
        Assert.Throws<ArgumentException>(() =>
            GitOpsSyncService.BuildGitHubTreeUri("https://github.com/contoso/repo", branch));
        Assert.Throws<ArgumentException>(() =>
            GitOpsSyncService.BuildGitLabTreeUri("https://gitlab.corp.local/it/repo", branch, "manifests"));
    }

    [Fact]
    public void BuildTreeUris_SupportGitHubAndSelfHostedGitLab()
    {
        var gh = GitOpsSyncService.BuildGitHubTreeUri("https://github.com/contoso/winget-repo.git", "release/v1");
        Assert.Equal("https://api.github.com/repos/contoso/winget-repo/git/trees/release/v1?recursive=1",
            gh.AbsoluteUri);

        var gl = GitOpsSyncService.BuildGitLabTreeUri("https://gitlab.corp.local/it/winget-repo", "main", "manifests", 2);
        Assert.Equal(
            "https://gitlab.corp.local/api/v4/projects/it%2Fwinget-repo/repository/tree?ref=main&recursive=true&per_page=100&page=2&path=manifests",
            gl.AbsoluteUri);
    }

    [Fact]
    public void ParseTreeJson_FiltersYamlBlobsAndDetectsTruncation()
    {
        const string ghJson = """
                              {
                                "truncated": true,
                                "tree": [
                                  { "path": "manifests/Contoso.App/1.0/app.yaml", "type": "blob" },
                                  { "path": "manifests/Contoso.App/1.0", "type": "tree" },
                                  { "path": "other/ignore.yaml", "type": "blob" },
                                  { "path": "manifests/readme.md", "type": "blob" }
                                ]
                              }
                              """;

        var (ghPaths, truncated) = GitOpsSyncService.ParseGitHubTreeJson(ghJson, "manifests");
        Assert.True(truncated);
        Assert.Equal(["manifests/Contoso.App/1.0/app.yaml"], ghPaths);

        const string glJson = """
                              [
                                { "path": "manifests/Fabrikam/1.2/fab.yml", "type": "blob" },
                                { "path": "manifests/Fabrikam/1.2", "type": "tree" }
                              ]
                              """;

        var glPaths = GitOpsSyncService.ParseGitLabTreeJson(glJson, "manifests");
        Assert.Equal(["manifests/Fabrikam/1.2/fab.yml"], glPaths);
    }

    [Fact]
    public void SplitManifestBatches_SeparatesMultipleSingletonFiles()
    {
        var files = new[]
        {
            new YamlManifestFileInput("a.yaml", "ManifestType: singleton\nPackageIdentifier: A"),
            new YamlManifestFileInput("b.yaml", "ManifestType: singleton\nPackageIdentifier: B"),
        };

        var batches = GitOpsSyncService.SplitManifestBatches(files);

        Assert.Equal(2, batches.Count);
        Assert.Single(batches[0]);
        Assert.Single(batches[1]);

        var multiFileWithComment = new[]
        {
            new YamlManifestFileInput("v.yaml", "# Not a ManifestType: singleton\nManifestType: version"),
            new YamlManifestFileInput("i.yaml", "ManifestType: installer"),
        };
        Assert.Single(GitOpsSyncService.SplitManifestBatches(multiFileWithComment));
    }
}
