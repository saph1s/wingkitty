using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Testcontainers.PostgreSql;
using WingKitty.Api.Middleware;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using Xunit;

namespace WingKitty.IntegrationTests.WinGet;

public sealed class WinGetEndpointTests
{
    private static readonly string[] DemoTags = ["corp", "demo"];

    [Theory]
    [InlineData("/s/corp-prod/api/information", true, "corp-prod", null)]
    [InlineData("/s/corp-prod/t/wk_secret123/api/manifestSearch", true, "corp-prod", "wk_secret123")]
    [InlineData("/s/corp-prod/t/wk_secret123/api/packageManifests/Contoso.App", true, "corp-prod", "wk_secret123")]
    [InlineData("/s/corp-prod/invalid", false, "", null)]
    public void WinGetAuthMiddleware_TryParseRoute_HandlesUrlTokenAndPublicRoutes(
        string path,
        bool expectedValid,
        string expectedSlug,
        string? expectedToken)
    {
        var parsed = WinGetAuthMiddleware.TryParseWinGetRoute(path, out var slug, out var token);
        Assert.Equal(expectedValid, parsed);
        if (expectedValid)
        {
            Assert.Equal(expectedSlug, slug);
            Assert.Equal(expectedToken, token);
        }
    }

    [Theory]
    [InlineData("10.1.2.3", new[] { "10.0.0.0/8" }, true)]
    [InlineData("::ffff:10.1.2.3", new[] { "10.0.0.0/8" }, true)]
    [InlineData("192.168.1.50", new[] { "10.0.0.0/8" }, false)]
    [InlineData("fd00::42", new[] { "fd00::/48" }, true)]
    public void WinGetAuthMiddleware_IsIpAllowed_EvaluatesCidrs(string ip, string[] cidrs, bool expected)
    {
        var address = IPAddress.Parse(ip);
        Assert.Equal(expected, WinGetAuthMiddleware.IsIpAllowed(address, cidrs));
    }

    [Fact]
    public async Task EndToEnd_ChunkedUploadPublishAndWinGetRestFlow_WorksOnPostgreSql18()
    {
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable("WINGKITTY_RUN_CONTAINER_TESTS"), "true",
                StringComparison.OrdinalIgnoreCase),
            "Set WINGKITTY_RUN_CONTAINER_TESTS=true with a running Podman/Docker engine to execute PostgreSQL 18 Testcontainers tests.");

        var ct = TestContext.Current.CancellationToken;
        var tempBlobs = Path.Combine(Path.GetTempPath(), $"wk-e2e-blobs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBlobs);

        try
        {
            await using var pg = new PostgreSqlBuilder("postgres:18-alpine")
                .WithDatabase("wingkitty_e2e")
                .WithUsername("wingkitty")
                .WithPassword("wingkitty")
                .Build();
            await pg.StartAsync(ct);

            await using var factory = new PgWebApplicationFactory(pg.GetConnectionString(), tempBlobs);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
            });

            // 1. Initial admin setup
            var setupResp = await client.PostAsJsonAsync(
                "/api/v1/auth/setup",
                new
                {
                    username = "admin", password = "SuperSecretPassword123!", email = "admin@corp.local",
                    displayName = "Admin"
                },
                ct);
            Assert.Equal(HttpStatusCode.Created, setupResp.StatusCode);

            // 2. Create UrlToken feed
            var feedResp = await client.PostAsJsonAsync(
                "/api/v1/feeds",
                new { slug = "corp", displayName = "Corporate", authMode = "UrlToken", deliveryMode = "Proxied" },
                ct);
            Assert.Equal(HttpStatusCode.Created, feedResp.StatusCode);
            var feedJson = await feedResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            var feedId = feedJson.GetProperty("id").GetGuid();

            // 3. Issue a feed token
            var tokenResp = await client.PostAsJsonAsync(
                "/api/v1/feeds/corp/tokens",
                new { name = "gpo-default" },
                ct);
            Assert.Equal(HttpStatusCode.Created, tokenResp.StatusCode);
            var tokenJson = await tokenResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            var rawToken = tokenJson.GetProperty("rawToken").GetString()!;

            // 4. Chunked upload of binary installer
            var installerBytes = Encoding.UTF8.GetBytes("MZ-FAKE-INSTALLER-PAYLOAD-FOR-E2E");
            var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(installerBytes));

            var initResp = await client.PostAsJsonAsync(
                "/api/v1/uploads/init",
                new
                {
                    feedId, fileName = "ContosoApp.msi", contentType = "application/octet-stream",
                    expectedSizeBytes = installerBytes.Length
                },
                ct);
            Assert.Equal(HttpStatusCode.Created, initResp.StatusCode);
            var uploadId = (await initResp.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("uploadId")
                .GetGuid();

            using (var partContent = new ByteArrayContent(installerBytes))
            {
                var partResp = await client.PutAsync($"/api/v1/uploads/{uploadId}/parts/1", partContent, ct);
                Assert.Equal(HttpStatusCode.OK, partResp.StatusCode);
            }

            var completeResp = await client.PostAsJsonAsync(
                $"/api/v1/uploads/{uploadId}/complete",
                new { expectedSha256 },
                ct);
            Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);

            // 5. Publish package bound to the uploaded CAS blob
            var pubResp = await client.PostAsJsonAsync(
                "/api/v1/feeds/corp/packages",
                new
                {
                    packageIdentifier = "Contoso.DemoApp",
                    packageVersion = "1.2.3",
                    packageName = "Contoso Demo App",
                    publisher = "Contoso",
                    license = "Proprietary",
                    shortDescription = "Demo corporate package",
                    tags = DemoTags,
                    installers = new[]
                    {
                        new
                        {
                            architecture = "x64",
                            installerType = "msi",
                            blobSha256 = expectedSha256,
                            productCode = "{12345678-1234-1234-1234-1234567890AB}",
                        },
                    },
                    publishImmediately = true,
                },
                ct);
            Assert.Equal(HttpStatusCode.Created, pubResp.StatusCode);

            // 6. Unauthorized WinGet call without token -> 401 WinGetError[]
            var unauthResp = await client.GetAsync("/s/corp/api/information", ct);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
            var errors =
                WinGetJsonSerializer.Deserialize<IReadOnlyList<WinGetError>>(
                    await unauthResp.Content.ReadAsStringAsync(ct));
            Assert.NotNull(errors);
            Assert.Single(errors);

            // 7. WinGet GET /information
            var infoResp = await client.GetAsync($"/s/corp/t/{rawToken}/api/information", ct);
            Assert.Equal(HttpStatusCode.OK, infoResp.StatusCode);
            var info = WinGetJsonSerializer.Deserialize<InformationResponse>(
                await infoResp.Content.ReadAsStringAsync(ct));
            Assert.Equal("WingKitty.corp", info?.Data.SourceIdentifier);

            // 8. WinGet POST /manifestSearch (empty -> 204; match -> 200)
            using (var emptyReq =
                   new StringContent("{\"Query\":{\"KeyWord\":\"DoesNotExist\",\"MatchType\":\"Substring\"}}",
                       Encoding.UTF8, "application/json"))
            {
                var emptyResp = await client.PostAsync($"/s/corp/t/{rawToken}/api/manifestSearch", emptyReq, ct);
                Assert.Equal(HttpStatusCode.NoContent, emptyResp.StatusCode);
            }

            using (var searchReq = new StringContent("{\"Query\":{\"KeyWord\":\"Demo\",\"MatchType\":\"Substring\"}}",
                       Encoding.UTF8, "application/json"))
            {
                var searchResp = await client.PostAsync($"/s/corp/t/{rawToken}/api/manifestSearch", searchReq, ct);
                Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
                var search =
                    WinGetJsonSerializer.Deserialize<ManifestSearchResponse>(
                        await searchResp.Content.ReadAsStringAsync(ct));
                Assert.NotNull(search);
                Assert.Single(search.Data);
                Assert.Equal("Contoso.DemoApp", search.Data[0].PackageIdentifier);
            }

            // 9. WinGet GET /packageManifests/{id} + download via DataProtection /dl/ URL
            var manifestResp = await client.GetAsync($"/s/corp/t/{rawToken}/api/packageManifests/Contoso.DemoApp", ct);
            Assert.Equal(HttpStatusCode.OK, manifestResp.StatusCode);
            var manifest =
                WinGetJsonSerializer.Deserialize<PackageManifestResponse>(
                    await manifestResp.Content.ReadAsStringAsync(ct));
            var installerUrl = manifest?.Data?.Versions?[0].Installers?[0].InstallerUrl;
            Assert.NotNull(installerUrl);

            var downloadPath = new Uri(installerUrl).PathAndQuery;
            var dlResp = await client.GetAsync(downloadPath, ct);
            Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
            var downloadedBytes = await dlResp.Content.ReadAsByteArrayAsync(ct);
            Assert.Equal(installerBytes, downloadedBytes);
        }
        finally
        {
            if (Directory.Exists(tempBlobs))
                Directory.Delete(tempBlobs, recursive: true);
        }
    }

    private sealed class PgWebApplicationFactory(string connectionString, string localBlobsPath)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("WingKitty:BackgroundJobs:Enabled", "false");
            builder.UseSetting("WingKitty:Logging:DisableNLog", "true");
            builder.UseSetting("WingKitty:PublicBaseUrl", "http://localhost");
            builder.UseSetting("WingKitty:Database:ConnectionString", connectionString);
            builder.UseSetting("WingKitty:Database:AutoMigrate", "true");
            builder.UseSetting("WingKitty:Storage:Provider", "Local");
            builder.UseSetting("WingKitty:Storage:DeliveryMode", "Proxied");
            builder.UseSetting("WingKitty:Storage:LocalPath", localBlobsPath);
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["WingKitty:PublicBaseUrl"] = "http://localhost",
                    ["WingKitty:Database:ConnectionString"] = connectionString,
                    ["WingKitty:Database:AutoMigrate"] = "true",
                    ["WingKitty:Storage:Provider"] = "Local",
                    ["WingKitty:Storage:DeliveryMode"] = "Proxied",
                    ["WingKitty:Storage:LocalPath"] = localBlobsPath,
                });
            });
        }
    }
}
