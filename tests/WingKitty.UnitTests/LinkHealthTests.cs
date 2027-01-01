using System.Net;
using System.Security.Cryptography;
using System.Text;
using WingKitty.Core.Data.Enums;
using WingKitty.Core.Features.LinkHealth;
using WingKitty.Core.Features.Notifications;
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

    [Fact]
    public void ResolveEffectiveStatus_PreservesHashDriftWhenHashNotVerified()
    {
        var unverifiedHealthy = new LinkProbeOutcome(LinkHealthStatus.Healthy, false, null, 200, "Skipped");
        Assert.Equal(
            LinkHealthStatus.HashDrift,
            LinkHealthMonitorService.ResolveEffectiveStatus(LinkHealthStatus.HashDrift, unverifiedHealthy));

        var verifiedHealthy = new LinkProbeOutcome(LinkHealthStatus.Healthy, true, new string('a', 64), 200, null);
        Assert.Equal(
            LinkHealthStatus.Healthy,
            LinkHealthMonitorService.ResolveEffectiveStatus(LinkHealthStatus.HashDrift, verifiedHealthy));
    }

    [Fact]
    public async Task ProbeUrlAsync_WhenStreamExceedsLimitWithoutContentLength_PreservesHashDrift()
    {
        var oversizedPayload = new byte[2048];
        using var client = new HttpClient(new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.OK);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(oversizedPayload)),
            };
        }));

        var outcome = await LinkHealthMonitorService.ProbeUrlAsync(
            client, "http://127.0.0.1/stream.msi", new string('f', 64), verifyHash: true, AllowLoopbackOptions,
            TestContext.Current.CancellationToken);

        Assert.Equal(LinkHealthStatus.Healthy, outcome.Status);
        Assert.False(outcome.HashVerified);
        Assert.Equal(
            LinkHealthStatus.HashDrift,
            LinkHealthMonitorService.ResolveEffectiveStatus(LinkHealthStatus.HashDrift, outcome));
    }

    [Theory]
    [InlineData("::ffff:0:1.2.3.4", true)]
    [InlineData("192.0.2.1", true)]
    [InlineData("198.51.100.1", true)]
    [InlineData("203.0.113.1", true)]
    [InlineData("192.88.99.1", true)]
    [InlineData("2001:db8::1", true)]
    public void NotificationChannelHelpers_SsrfBlocklist_BlocksAdditionalReservedRanges(
        string ip,
        bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, NotificationChannelHelpers.IsBlockedNetworkAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void NotificationChannelHelpers_ParseConfig_IsCaseInsensitive()
    {
        var cfg = NotificationChannelHelpers.ParseConfig("{\"WebhookUrl\":\"https://example.com/hook\"}");

        Assert.Equal("https://example.com/hook", cfg["webhookurl"]);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
