using System.Net;
using System.Security.Cryptography;
using System.Text;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.LinkHealth;
using WingKitty.Core.Options;
using Xunit;

namespace WingKitty.UnitTests;

public sealed class LinkHealthTests
{
    private static readonly WingKittyOptions AllowLoopbackOptions = new()
    {
        Upstream = new UpstreamOptions { AllowPrivateNetworkUrls = true },
        LinkHealth = new LinkHealthOptions { Enabled = true, VerifyHash = true, MaxHashCheckBytes = 1024 },
    };

    [Fact]
    public async Task ProbeUrlAsync_WhenHeadOkAndHashMatches_ReturnsHealthy()
    {
        var payload = Encoding.UTF8.GetBytes("installer-ok-bytes");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));

        using var client = new HttpClient(new StubHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(req.Method == HttpMethod.Head ? [] : payload),
            };
            resp.Content.Headers.ContentLength = payload.Length;
            return resp;
        }));

        var outcome = await LinkHealthMonitorService.ProbeUrlAsync(
            client, "http://127.0.0.1/app.msi", sha256, verifyHash: true, AllowLoopbackOptions,
            TestContext.Current.CancellationToken);

        Assert.Equal(LinkHealthStatus.Healthy, outcome.Status);
        Assert.True(outcome.HashVerified);
        Assert.Equal(sha256, outcome.ObservedSha256);
    }

    [Fact]
    public async Task ProbeUrlAsync_WhenHashDiffers_ReturnsHashDrift()
    {
        var payload = Encoding.UTF8.GetBytes("tampered-bytes");
        var expectedSha = new string('a', 64);

        using var client = new HttpClient(new StubHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(req.Method == HttpMethod.Head ? [] : payload),
            };
            resp.Content.Headers.ContentLength = payload.Length;
            return resp;
        }));

        var outcome = await LinkHealthMonitorService.ProbeUrlAsync(
            client, "http://127.0.0.1/app.msi", expectedSha, verifyHash: true, AllowLoopbackOptions,
            TestContext.Current.CancellationToken);

        Assert.Equal(LinkHealthStatus.HashDrift, outcome.Status);
        Assert.True(outcome.HashVerified);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload)), outcome.ObservedSha256);
    }

    [Fact]
    public async Task ProbeUrlAsync_WhenHeadReturns405_FallsBackToRangeGet()
    {
        using var client = new HttpClient(new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);

            Assert.NotNull(req.Headers.Range);
            return new HttpResponseMessage(HttpStatusCode.PartialContent);
        }));

        var outcome = await LinkHealthMonitorService.ProbeUrlAsync(
            client, "http://127.0.0.1/app.exe", new string('b', 64), verifyHash: false, AllowLoopbackOptions,
            TestContext.Current.CancellationToken);

        Assert.Equal(LinkHealthStatus.Healthy, outcome.Status);
        Assert.False(outcome.HashVerified);
        Assert.Equal(206, outcome.HttpStatusCode);
    }

    [Fact]
    public async Task ProbeUrlAsync_When404_ReturnsBroken()
    {
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));

        var outcome = await LinkHealthMonitorService.ProbeUrlAsync(
            client, "http://127.0.0.1/missing.msi", new string('c', 64), verifyHash: true, AllowLoopbackOptions,
            TestContext.Current.CancellationToken);

        Assert.Equal(LinkHealthStatus.Broken, outcome.Status);
        Assert.Equal(404, outcome.HttpStatusCode);
    }

    [Fact]
    public async Task ProbeUrlAsync_WhenOversized_SkipsHashAndReturnsHealthy()
    {
        using var client = new HttpClient(new StubHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            resp.Content.Headers.ContentLength = 999_999;
            return resp;
        }));

        var outcome = await LinkHealthMonitorService.ProbeUrlAsync(
            client, "http://127.0.0.1/huge.msi", new string('d', 64), verifyHash: true, AllowLoopbackOptions,
            TestContext.Current.CancellationToken);

        Assert.Equal(LinkHealthStatus.Healthy, outcome.Status);
        Assert.False(outcome.HashVerified);
    }

    [Fact]
    public async Task ProbeUrlAsync_WhenAirGapEnabled_ThrowsInvalidOperationException()
    {
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var airGap = new WingKittyOptions { Network = new NetworkOptions { AirGap = true } };

        await Assert.ThrowsAsync<WingKitty.Core.Features.Upstream.AirGapDisabledException>(() =>
            LinkHealthMonitorService.ProbeUrlAsync(
                client, "https://example.com/app.msi", new string('e', 64), verifyHash: false, airGap,
                TestContext.Current.CancellationToken));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
