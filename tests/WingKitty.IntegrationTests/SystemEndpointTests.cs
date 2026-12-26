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

    public sealed class TestingFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
        }
    }
}
