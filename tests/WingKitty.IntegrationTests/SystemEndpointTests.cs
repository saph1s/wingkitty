using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using WingKitty.Api.Endpoints.System;
using Xunit;

namespace WingKitty.IntegrationTests;

public sealed class SystemEndpointTests(SystemEndpointTests.TestingFactory factory)
    : IClassFixture<SystemEndpointTests.TestingFactory>
{
    [Fact]
    public async Task Healthz_ReturnsOk()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();

        var response = await client.GetAsync(new Uri("/healthz", UriKind.Relative), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task SystemInfo_ReturnsExpectedRuntimeMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();

        var info = await client.GetFromJsonAsync<SystemInfoResponse>(
            new Uri("/api/v1/system/info", UriKind.Relative),
            ct);

        Assert.NotNull(info);
        Assert.Equal("WingKitty", info.Name);
        Assert.Contains("1.10.0", info.SupportedWinGetApiVersions);
        Assert.Contains("1.12.0", info.SupportedWinGetApiVersions);
    }

    [Fact]
    public async Task OpenApiV1_ReturnsValidJsonDocument()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();

        var response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("/api/v1/system/info", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/auth/login", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/feeds", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/rbac/roles", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/uploads/init", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/uploads/repackage-msi", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/feeds/topology", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/approvals", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/audit/events", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/notifications/rules", body, StringComparison.Ordinal);
        Assert.Contains("/api/v1/dashboard/summary", body, StringComparison.Ordinal);
        Assert.DoesNotContain("/s/{feedSlug}", body, StringComparison.Ordinal);

        var exportPath = Environment.GetEnvironmentVariable("WINGKITTY_EXPORT_OPENAPI_PATH");
        if (!string.IsNullOrWhiteSpace(exportPath))
            await File.WriteAllTextAsync(exportPath, body, ct);
    }

    [Fact]
    public async Task ManagementApi_ValidationError_UsesApiErrorEnvelope()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            new Uri("/api/v1/auth/login", UriKind.Relative),
            new { username = "", password = "" },
            ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.Contains("\"code\":\"validation_error\"", body, StringComparison.Ordinal);
        Assert.Contains("\"errors\":", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WinGetRoute_InvalidPath_ReturnsWinGetErrorArrayNotProblemDetails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();

        var response = await client.GetAsync(new Uri("/s/corp/badpath", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.StartsWith("[", body.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("\"ErrorCode\":404", body, StringComparison.Ordinal);
        Assert.Contains("\"ErrorMessage\":", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StaticSpaAssets_AndDottedDeepLinks_AreServedCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempWebRoot = Path.Combine(Path.GetTempPath(), $"wk-wwwroot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempWebRoot, "_nuxt"));
        await File.WriteAllTextAsync(Path.Combine(tempWebRoot, "index.html"),
            "<!doctype html><div id=\"__nuxt\"></div>", ct);
        await File.WriteAllTextAsync(Path.Combine(tempWebRoot, "favicon.ico"), "ICON-BYTES", ct);
        await File.WriteAllTextAsync(Path.Combine(tempWebRoot, "_nuxt", "entry.test.js"), "console.log('wk');", ct);

        try
        {
            await using var webFactory = factory.WithWebHostBuilder(b => b.UseWebRoot(tempWebRoot));
            using var client = webFactory.CreateClient();

            // 1. Real Nuxt hashed asset must be served by UseStaticFiles (not intercepted by MapFallback)
            var assetResp = await client.GetAsync(new Uri("/_nuxt/entry.test.js", UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.OK, assetResp.StatusCode);
            Assert.Equal("console.log('wk');", await assetResp.Content.ReadAsStringAsync(ct));
            Assert.Contains("immutable", assetResp.Headers.CacheControl?.ToString() ?? string.Empty,
                StringComparison.OrdinalIgnoreCase);

            // 2. Real root static file must return its actual bytes, not index.html
            var iconResp = await client.GetAsync(new Uri("/favicon.ico", UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.OK, iconResp.StatusCode);
            Assert.Equal("ICON-BYTES", await iconResp.Content.ReadAsStringAsync(ct));

            // 3. Missing /_nuxt/ asset must return 404 (not index.html)
            var missingAssetResp = await client.GetAsync(new Uri("/_nuxt/nonexistent.js", UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.NotFound, missingAssetResp.StatusCode);

            // 4. Dotted SPA deep link (WinGet PackageIdentifier) must fall back to index.html with 200 OK
            var deepLinkResp = await client.GetAsync(
                new Uri("/feeds/company-all/packages/Contoso.Agent", UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.OK, deepLinkResp.StatusCode);
            Assert.Contains("__nuxt", await deepLinkResp.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            // 5. Unknown API route must return 404 (not index.html)
            var missingApiResp = await client.GetAsync(new Uri("/api/v1/does-not-exist", UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.NotFound, missingApiResp.StatusCode);
        }
        finally
        {
            if (Directory.Exists(tempWebRoot))
                Directory.Delete(tempWebRoot, recursive: true);
        }
    }

    public sealed class TestingFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
        }
    }
}
