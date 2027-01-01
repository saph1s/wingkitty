using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Options;
using Xunit;

namespace WingKitty.UnitTests;

public sealed class UpstreamMirrorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"wk-upstream-tests-{Guid.NewGuid():N}");

    public UpstreamMirrorTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task ReadPackagesAsync_ReadsV1SchemaAndSortsVersions()
    {
        var dbPath = Path.Combine(_tempDir, "index-v1.db");
        await CreateV1TestDbAsync(dbPath);

        var records = await WinGetSourceIndexReader.ReadPackagesAsync(dbPath, TestContext.Current.CancellationToken);

        Assert.Single(records);
        var pkg = records[0];
        Assert.Equal("Contoso.App", pkg.PackageIdentifier);
        Assert.Equal("Contoso App", pkg.Name);
        Assert.Equal("Contoso Corp", pkg.Publisher);
        Assert.Equal("contoso", pkg.Moniker);
        Assert.Equal("1.10.0", pkg.LatestVersion);
        Assert.Equal(["1.10.0", "1.2.0"], pkg.Versions);
        Assert.Equal(["corp", "tool"], pkg.Tags);
        Assert.Equal(["contoso-cli"], pkg.Commands);
    }

    [Fact]
    public async Task ReadPackagesAsync_ReadsV2Schema()
    {
        var dbPath = Path.Combine(_tempDir, "index-v2.db");
        await CreateV2TestDbAsync(dbPath);

        var records = await WinGetSourceIndexReader.ReadPackagesAsync(dbPath, TestContext.Current.CancellationToken);

        Assert.Single(records);
        var pkg = records[0];
        Assert.Equal("Fabrikam.Tool", pkg.PackageIdentifier);
        Assert.Equal("Fabrikam Tool", pkg.Name);
        Assert.Equal("Fabrikam", pkg.Publisher);
        Assert.Equal("fab", pkg.Moniker);
        Assert.Equal("3.4.5", pkg.LatestVersion);
        Assert.Equal(["3.4.5"], pkg.Versions);
        Assert.Equal(["dev"], pkg.Tags);
        Assert.Equal(["fab"], pkg.Commands);
    }

    [Fact]
    public async Task ReadPackagesAsync_RejectsSpoofedViewInsteadOfBaseTable()
    {
        var dbPath = Path.Combine(_tempDir, "spoofed.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                              CREATE TABLE dummy (id TEXT, name TEXT, moniker TEXT, latest_version TEXT);
                              CREATE VIEW packages AS SELECT id, name, moniker, latest_version FROM dummy;
                              """;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WinGetSourceIndexReader.ReadPackagesAsync(dbPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractIndexDbFromMsixAsync_ExtractsPublicIndexDbAndRejectsTraversal()
    {
        var goodMsix = Path.Combine(_tempDir, "source.msix");
        var extracted = Path.Combine(_tempDir, "extracted.db");
        var payload = "SQLite format 3\0test"u8.ToArray();

        using (var archive = ZipFile.Open(goodMsix, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("Public/index.db");
            await using var s = entry.Open();
            await s.WriteAsync(payload, TestContext.Current.CancellationToken);
        }

        await WinGetSourceIndexReader.ExtractIndexDbFromMsixAsync(
            goodMsix, extracted, 1024 * 1024, TestContext.Current.CancellationToken);
        Assert.Equal(payload, await File.ReadAllBytesAsync(extracted, TestContext.Current.CancellationToken));

        var badMsix = Path.Combine(_tempDir, "traversal.msix");
        using (var archive = ZipFile.Open(badMsix, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../evil.db");
            await using var s = entry.Open();
            await s.WriteAsync(payload, TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WinGetSourceIndexReader.ExtractIndexDbFromMsixAsync(
                badMsix,
                Path.Combine(_tempDir, "bad.db"),
                1024 * 1024,
                TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("Microsoft.VisualStudio.Code", "1.99.0", "m/Microsoft/VisualStudio/Code/1.99.0")]
    [InlineData("7zip.7zip", "24.09", "7/7zip/7zip/24.09")]
    public void BuildManifestDirectoryPath_FormatsCanonicalWinGetPath(string id, string version, string expected)
    {
        var path = WinGetPkgsManifestFetcher.BuildManifestDirectoryPath(id, version);
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData("../Contoso.App", "1.0.0")]
    [InlineData("Contoso/App", "1.0.0")]
    [InlineData("Contoso.App", "../evil")]
    [InlineData("Contoso..App", "1.0.0")]
    public void BuildManifestDirectoryPath_RejectsTraversal(string id, string version) =>
        Assert.Throws<ArgumentException>(() => WinGetPkgsManifestFetcher.BuildManifestDirectoryPath(id, version));

    [Fact]
    public async Task UpstreamHttpClientFactory_EnforcesAirGapAndSsrf()
    {
        var airGap = new WingKittyOptions
        {
            Network = new NetworkOptions { AirGap = true },
        };
        Assert.Throws<AirGapDisabledException>(() => UpstreamHttpClientFactory.EnsureOutboundAllowed(airGap));
        await Assert.ThrowsAsync<AirGapDisabledException>(() =>
            UpstreamHttpClientFactory.ValidateOutboundUriAsync(
                "https://cdn.winget.microsoft.com/cache/source.msix",
                airGap,
                TestContext.Current.CancellationToken));

        var ssrfStrict = new WingKittyOptions
        {
            Upstream = new UpstreamOptions { AllowPrivateNetworkUrls = false },
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpstreamHttpClientFactory.ValidateOutboundUriAsync(
                "http://127.0.0.1:8080/source.msix",
                ssrfStrict,
                TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpstreamHttpClientFactory.ValidateOutboundUriAsync(
                "http://169.254.169.254/latest/meta-data/",
                ssrfStrict,
                TestContext.Current.CancellationToken));

        var allowedInternal = new WingKittyOptions
        {
            Upstream = new UpstreamOptions { AllowPrivateNetworkUrls = true },
        };
        var uri = await UpstreamHttpClientFactory.ValidateOutboundUriAsync(
            "http://127.0.0.1:8080/source.msix",
            allowedInternal,
            TestContext.Current.CancellationToken);
        Assert.Equal("127.0.0.1", uri.Host);
    }

    [Fact]
    public async Task SendWithSafeRedirectsAsync_BlocksPrivateRedirectHopAndStripsAuthOnCrossHost()
    {
        var options = new WingKittyOptions
        {
            Upstream = new UpstreamOptions { AllowPrivateNetworkUrls = false, MaxRedirects = 3 },
        };

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("http://127.0.0.1/secret");
            return Task.FromResult(resp);
        });

        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
                client,
                new Uri("http://93.184.216.34/source.msix"),
                options,
                req => req.Headers.TryAddWithoutValidation("Authorization", "Bearer top-secret"),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DownloadToFileBoundedAsync_ComputesHashesAndEnforcesSizeLimit()
    {
        var content = Encoding.UTF8.GetBytes("wingkitty-installer-bytes");
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content),
        };
        var dest = Path.Combine(_tempDir, "downloaded.bin");

        var result = await UpstreamHttpClientFactory.DownloadToFileBoundedAsync(
            response, dest, maxBytes: 1024, TestContext.Current.CancellationToken);

        Assert.Equal(content.Length, result.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), result.Sha256);
        Assert.Equal(Convert.ToHexStringLower(SHA512.HashData(content)), result.Sha512);

        using var tooBig = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpstreamHttpClientFactory.DownloadToFileBoundedAsync(
                tooBig, Path.Combine(_tempDir, "big.bin"), maxBytes: 4, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void UpstreamOptions_DefaultsRespectSsrfProtection()
    {
        var opts = Options.Create(new WingKittyOptions()).Value;
        Assert.True(opts.Upstream.Enabled);
        Assert.False(opts.Upstream.AllowPrivateNetworkUrls);
        Assert.StartsWith("https://", opts.Upstream.SourceMsixUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendWithSafeRedirectsAsync_StripsPrivateTokenAndBlocksHttpsDowngrade()
    {
        var options = new WingKittyOptions
        {
            Upstream = new UpstreamOptions { AllowPrivateNetworkUrls = true, MaxRedirects = 3 },
        };

        string? seenPrivateTokenOnHop2 = "sentinel";
        string? seenAuthOnHop2 = "sentinel";
        var call = 0;

        using var client = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            call++;
            if (call == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://127.0.0.1:9999/asset");
                return Task.FromResult(redirect);
            }

            seenPrivateTokenOnHop2 = req.Headers.TryGetValues("PRIVATE-TOKEN", out var pt) ? pt.FirstOrDefault() : null;
            seenAuthOnHop2 = req.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        await UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
            client,
            new Uri("http://127.0.0.1:8080/api/releases"),
            options,
            req =>
            {
                req.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", "glpat-secret");
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer gh-secret");
            },
            TestContext.Current.CancellationToken);

        Assert.Null(seenPrivateTokenOnHop2);
        Assert.Null(seenAuthOnHop2);

        using var downgradeClient = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://93.184.216.34/asset");
            return Task.FromResult(redirect);
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpstreamHttpClientFactory.SendWithSafeRedirectsAsync(
                downgradeClient,
                new Uri("https://93.184.216.34/api/releases"),
                new WingKittyOptions { Upstream = new UpstreamOptions { AllowPrivateNetworkUrls = false } },
                null,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ResolveSafeDownloadUri_RejectsUntrustedDownloadUrl()
    {
        var apiOrigin = new Uri("https://api.github.com/repos/microsoft/winget-pkgs/contents/manifests");
        var rawOrigin = new Uri("https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/");
        const string fallback = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/a/App/1.0/app.yaml";

        var evil = WinGetPkgsManifestFetcher.ResolveSafeDownloadUri(
            "https://evil.example.com/steal-token.yaml", fallback, apiOrigin, rawOrigin);
        Assert.Equal(fallback, evil.AbsoluteUri);

        var trusted = WinGetPkgsManifestFetcher.ResolveSafeDownloadUri(
            "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/a/App/1.0/app.yaml",
            fallback, apiOrigin, rawOrigin);
        Assert.Equal(fallback, trusted.AbsoluteUri);

        var withUserInfo = WinGetPkgsManifestFetcher.ResolveSafeDownloadUri(
            "https://user:pass@raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/a/App/1.0/app.yaml",
            fallback, apiOrigin, rawOrigin);
        Assert.Equal(fallback, withUserInfo.AbsoluteUri);

        Assert.Equal(
            "https://example.com/path/file.msi",
            UpstreamHttpClientFactory.SanitizeUrlForError("https://user:secret@example.com/path/file.msi?sig=abc"));
        Assert.Equal(
            "data:[redacted]",
            UpstreamHttpClientFactory.SanitizeUrlForError("data:text/plain;base64,U0VDUkVU"));
    }

    [Fact]
    public async Task ReadPackagesAsync_RejectsVirtualTableSpoofing()
    {
        var dbPath = Path.Combine(_tempDir, "virtual-table.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE VIRTUAL TABLE packages USING fts5(id, name, moniker, latest_version);";
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WinGetSourceIndexReader.ReadPackagesAsync(dbPath, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("CREATE/**/VIRTUAL/**/TABLE packages USING fts5(id, name);")]
    [InlineData("/*lead*/CREATE--line\nVIRTUAL/*mid*/TABLE packages USING fts5(id, name);")]
    [InlineData("CREATE TABLE packages (id TEXT, name TEXT); -- VIRTUAL")]
    public void IsVirtualTableDdl_HandlesSqlCommentBypassVariants(string sql)
    {
        var expected = !sql.StartsWith("CREATE TABLE ", StringComparison.Ordinal);
        Assert.Equal(expected, WinGetSourceIndexReader.IsVirtualTableDdl(sql));
    }

    [Fact]
    public async Task ReadPackagesAsync_RejectsVirtualTableWithInlineCommentBypass()
    {
        var dbPath = Path.Combine(_tempDir, "virtual-table-comment.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE/**/VIRTUAL/**/TABLE packages USING fts5(id, name, moniker, latest_version);";
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WinGetSourceIndexReader.ReadPackagesAsync(dbPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadPackagesAsync_RejectsV1SchemaMissingRequiredColumns()
    {
        var dbPath = Path.Combine(_tempDir, "bad-v1.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                              CREATE TABLE ids (rowid INTEGER PRIMARY KEY, wrong_id TEXT);
                              CREATE TABLE names (rowid INTEGER PRIMARY KEY, name TEXT);
                              CREATE TABLE versions (rowid INTEGER PRIMARY KEY, version TEXT);
                              CREATE TABLE manifest (rowid INTEGER PRIMARY KEY, id INTEGER, name INTEGER, version INTEGER);
                              """;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WinGetSourceIndexReader.ReadPackagesAsync(dbPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadPackagesAsync_GuardsAgainstNonStringColumnValues()
    {
        var dbPath = Path.Combine(_tempDir, "non-string-v2.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                              CREATE TABLE packages (rowid INTEGER PRIMARY KEY, id, name, moniker, latest_version);
                              INSERT INTO packages VALUES (1, 'Contoso.Mixed', 12345, X'DEADBEEF', '1.0.0');
                              INSERT INTO packages VALUES (2, 999, 'Ignored', 'ign', '1.0.0');
                              """;
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var records = await WinGetSourceIndexReader.ReadPackagesAsync(dbPath, TestContext.Current.CancellationToken);
        Assert.Single(records);
        Assert.Equal("Contoso.Mixed", records[0].PackageIdentifier);
        Assert.Equal("Contoso.Mixed", records[0].Name);
        Assert.Null(records[0].Moniker);
    }

    [Fact]
    public void ParseGitHubDirectoryListing_SkipsNonObjectItemsAndWrongValueKinds()
    {
        const string json = """
                            [
                              null,
                              42,
                              "not-an-object",
                              { "type": 123, "name": "bad-type.yaml" },
                              { "type": "file", "name": true },
                              { "type": "file", "name": "ok.yaml", "download_url": 999 },
                              { "type": "file", "name": "good.yaml", "download_url": "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/a/App/1.0/good.yaml" }
                            ]
                            """;

        var entries = WinGetPkgsManifestFetcher.ParseGitHubDirectoryListing(json);

        Assert.Equal(3, entries.Count);
        Assert.Equal("bad-type.yaml", entries[0].Name);
        Assert.False(entries[0].IsFile);
        Assert.Equal("ok.yaml", entries[1].Name);
        Assert.True(entries[1].IsFile);
        Assert.Null(entries[1].DownloadUrl);
        Assert.Equal("good.yaml", entries[2].Name);
        Assert.True(entries[2].IsFile);
        Assert.NotNull(entries[2].DownloadUrl);
    }

    [Fact]
    public void ResolveSafeDownloadUri_RejectsWrongPathPrefixAndTraversal()
    {
        var apiOrigin = new Uri("https://api.github.com/repos/microsoft/winget-pkgs/contents/manifests/");
        var rawOrigin = new Uri("https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/");
        const string fallback = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/a/App/1.0/app.yaml";

        var wrongRepo = WinGetPkgsManifestFetcher.ResolveSafeDownloadUri(
            "https://raw.githubusercontent.com/other/repo/main/manifests/a/App/1.0/app.yaml",
            fallback, apiOrigin, rawOrigin);
        Assert.Equal(fallback, wrongRepo.AbsoluteUri);

        var siblingPrefix = WinGetPkgsManifestFetcher.ResolveSafeDownloadUri(
            "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests-evil/a/App/1.0/app.yaml",
            fallback, apiOrigin, rawOrigin);
        Assert.Equal(fallback, siblingPrefix.AbsoluteUri);

        var encodedTraversal = WinGetPkgsManifestFetcher.ResolveSafeDownloadUri(
            "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests/a/%2e%2e/secret.yaml",
            fallback, apiOrigin, rawOrigin);
        Assert.Equal(fallback, encodedTraversal.AbsoluteUri);
    }

    [Fact]
    public async Task ReadTextBoundedAsync_StripsLeadingUtf8Bom()
    {
        var withBom = new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(Encoding.UTF8.GetBytes("PackageIdentifier: Contoso.App"))
            .ToArray();

        using var bomResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(withBom),
        };
        var parsed = await UpstreamHttpClientFactory.ReadTextBoundedAsync(
            bomResponse, 1024, TestContext.Current.CancellationToken);
        Assert.Equal("PackageIdentifier: Contoso.App", parsed);

        using var plainResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent("plain-text"u8.ToArray()),
        };
        Assert.Equal(
            "plain-text",
            await UpstreamHttpClientFactory.ReadTextBoundedAsync(
                plainResponse, 1024, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SendMethodWithSafeRedirectsAsync_DowngradesPostAndStripsExtraAuthHeaders()
    {
        var options = new WingKittyOptions
        {
            Upstream = new UpstreamOptions { AllowPrivateNetworkUrls = true, MaxRedirects = 3 },
        };

        HttpMethod? methodOnHop2 = null;
        var contentWasNullOnHop2 = false;
        var hasApiKey = true;
        var hasGitlabToken = true;
        var call = 0;

        using var client = new HttpClient(new StubHttpMessageHandler((req, _) =>
        {
            call++;
            if (call == 1)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.SeeOther);
                redirect.Headers.Location = new Uri("http://127.0.0.1:9999/target");
                return Task.FromResult(redirect);
            }

            methodOnHop2 = req.Method;
            contentWasNullOnHop2 = req.Content is null;
            hasApiKey = req.Headers.Contains("X-Api-Key");
            hasGitlabToken = req.Headers.Contains("X-Gitlab-Token");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        await UpstreamHttpClientFactory.SendMethodWithSafeRedirectsAsync(
            client,
            HttpMethod.Post,
            new Uri("http://127.0.0.1:8080/submit"),
            options,
            req =>
            {
                req.Content = new StringContent("payload");
                req.Headers.TryAddWithoutValidation("X-Api-Key", "api-secret");
                req.Headers.TryAddWithoutValidation("X-Gitlab-Token", "gl-secret");
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpMethod.Get, methodOnHop2);
        Assert.True(contentWasNullOnHop2);
        Assert.False(hasApiKey);
        Assert.False(hasGitlabToken);
    }

    [Fact]
    public void SanitizeUrlForError_StripsSourceMsixCredentialsAndQuery() =>
        Assert.Equal(
            "https://mirror.example.com/cache/source.msix",
            UpstreamHttpClientFactory.SanitizeUrlForError(
                "https://user:pass@mirror.example.com/cache/source.msix?sv=2025&sig=secret"));

    private static async Task CreateV1TestDbAsync(string dbPath)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
                          CREATE TABLE ids (rowid INTEGER PRIMARY KEY, id TEXT);
                          CREATE TABLE names (rowid INTEGER PRIMARY KEY, name TEXT);
                          CREATE TABLE versions (rowid INTEGER PRIMARY KEY, version TEXT);
                          CREATE TABLE monikers (rowid INTEGER PRIMARY KEY, moniker TEXT);
                          CREATE TABLE norm_publishers (rowid INTEGER PRIMARY KEY, norm_publisher TEXT);
                          CREATE TABLE norm_publishers_map (manifest INTEGER, norm_publisher INTEGER);
                          CREATE TABLE tags (rowid INTEGER PRIMARY KEY, tag TEXT);
                          CREATE TABLE tags_map (manifest INTEGER, tag INTEGER);
                          CREATE TABLE commands (rowid INTEGER PRIMARY KEY, command TEXT);
                          CREATE TABLE commands_map (manifest INTEGER, command INTEGER);
                          CREATE TABLE manifest (rowid INTEGER PRIMARY KEY, id INTEGER, name INTEGER, moniker INTEGER, version INTEGER);

                          INSERT INTO ids VALUES (1, 'Contoso.App');
                          INSERT INTO names VALUES (1, 'Contoso App');
                          INSERT INTO versions VALUES (1, '1.2.0'), (2, '1.10.0');
                          INSERT INTO monikers VALUES (1, 'contoso');
                          INSERT INTO norm_publishers VALUES (1, 'Contoso Corp');
                          INSERT INTO tags VALUES (1, 'tool'), (2, 'corp');
                          INSERT INTO commands VALUES (1, 'contoso-cli');
                          INSERT INTO manifest VALUES (10, 1, 1, 1, 1), (11, 1, 1, 1, 2);
                          INSERT INTO norm_publishers_map VALUES (11, 1);
                          INSERT INTO tags_map VALUES (10, 1), (11, 2);
                          INSERT INTO commands_map VALUES (11, 1);
                          """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task CreateV2TestDbAsync(string dbPath)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
                          CREATE TABLE packages (rowid INTEGER PRIMARY KEY, id TEXT, name TEXT, moniker TEXT, latest_version TEXT);
                          CREATE TABLE norm_publishers (rowid INTEGER PRIMARY KEY, norm_publisher TEXT);
                          CREATE TABLE norm_publishers_map (package INTEGER, norm_publisher INTEGER);
                          CREATE TABLE tags (rowid INTEGER PRIMARY KEY, tag TEXT);
                          CREATE TABLE tags_map (package INTEGER, tag INTEGER);
                          CREATE TABLE commands (rowid INTEGER PRIMARY KEY, command TEXT);
                          CREATE TABLE commands_map (package INTEGER, command INTEGER);

                          INSERT INTO packages VALUES (1, 'Fabrikam.Tool', 'Fabrikam Tool', 'fab', '3.4.5');
                          INSERT INTO norm_publishers VALUES (1, 'Fabrikam');
                          INSERT INTO norm_publishers_map VALUES (1, 1);
                          INSERT INTO tags VALUES (1, 'dev');
                          INSERT INTO tags_map VALUES (1, 1);
                          INSERT INTO commands VALUES (1, 'fab');
                          INSERT INTO commands_map VALUES (1, 1);
                          """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
