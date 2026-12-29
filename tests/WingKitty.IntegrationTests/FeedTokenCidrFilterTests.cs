using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace WingKitty.IntegrationTests;

public sealed class FeedTokenCidrFilterTests
{
    private const string TestIpHeader = "X-Test-Client-Ip";
    private static readonly string[] DevScopes = ["feed:push", "feed:read"];
    private static readonly string[] ProdScopes = ["feed:promote"];
    private static readonly string[] DevCidrs = ["10.10.0.0/16"];
    private static readonly string[] ProdCidrs = ["10.20.0.0/16"];
    private static readonly string[] ExpandedDevCidrs = ["10.10.0.0/16", "203.0.113.0/24"];

    [Fact]
    public async Task FeedTokenCidrFilter_EnforcesAllowlistsAcrossFeedsUploadsPushPromoteAndInvalidatesCacheOnPg18()
    {
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable("WINGKITTY_RUN_CONTAINER_TESTS"), "true",
                StringComparison.OrdinalIgnoreCase),
            "Set WINGKITTY_RUN_CONTAINER_TESTS=true with a running Podman/Docker engine to execute PostgreSQL 18 Testcontainers tests.");

        var ct = TestContext.Current.CancellationToken;
        var tempBlobs = Path.Combine(Path.GetTempPath(), $"wk-cidr-blobs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBlobs);

        try
        {
            await using var pg = new PostgreSqlBuilder("postgres:18-alpine")
                .WithDatabase("wingkitty_cidr")
                .WithUsername("wingkitty")
                .WithPassword("wingkitty")
                .Build();
            await pg.StartAsync(ct);

            await using var factory = new CidrTestWebApplicationFactory(pg.GetConnectionString(), tempBlobs);
            using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
            });

            var setupResp = await adminClient.PostAsJsonAsync(
                "/api/v1/auth/setup",
                new
                {
                    username = "admin",
                    password = "SuperSecretPassword123!",
                    email = "admin@corp.local",
                    displayName = "Admin",
                },
                ct);
            Assert.Equal(HttpStatusCode.Created, setupResp.StatusCode);

            // Create two private feeds with distinct CIDR allowlists.
            var devFeedId = await CreateFeedAsync(adminClient, new
            {
                slug = "cidr-dev",
                displayName = "CIDR Dev",
                description = "Dev feed",
                feedType = "Hosted",
                authMode = "UrlToken",
                deliveryMode = "Proxied",
                allowAnonymousCatalog = false,
                allowedCidrs = DevCidrs,
            }, ct);

            await CreateFeedAsync(adminClient, new
            {
                slug = "cidr-prod",
                displayName = "CIDR Prod",
                description = "Prod feed",
                feedType = "Hosted",
                authMode = "UrlToken",
                deliveryMode = "Proxied",
                allowAnonymousCatalog = false,
                allowedCidrs = ProdCidrs,
            }, ct);

            var devToken = await CreateFeedTokenAsync(adminClient, "cidr-dev", "dev-ci", DevScopes, ct);
            var prodToken = await CreateFeedTokenAsync(adminClient, "cidr-prod", "prod-ci", ProdScopes, ct);

            using var tokenClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = false,
            });

            // 1. GET /api/v1/feeds/{slug}: blocked from disallowed IP, allowed from 10.10.x.x, admin session bypasses.
            using var getBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Get, "/api/v1/feeds/cidr-dev", devToken, "203.0.113.5", ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, getBlocked.StatusCode);

            using var getAllowed = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Get, "/api/v1/feeds/cidr-dev", devToken, "10.10.1.5", ct: ct);
            Assert.Equal(HttpStatusCode.OK, getAllowed.StatusCode);

            using var adminGetReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/feeds/cidr-dev");
            adminGetReq.Headers.Add(TestIpHeader, "203.0.113.5");
            using var adminGet = await adminClient.SendAsync(adminGetReq, ct);
            Assert.Equal(HttpStatusCode.OK, adminGet.StatusCode);

            // 2. POST /api/v1/feeds/{slug}/push: blocked before reaching push handler from disallowed IP.
            using var pushBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Post, "/api/v1/feeds/cidr-dev/push", devToken, "203.0.113.5",
                new { blobSha256 = new string('a', 64) }, ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, pushBlocked.StatusCode);

            // 3. Uploads group: init (JSON body feedId), upload part (uploadId -> session.FeedId), analyze (query feedId).
            using var initBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Post, "/api/v1/uploads/init", devToken, "203.0.113.5",
                new { feedId = devFeedId, fileName = "app.exe", expectedSizeBytes = 10 }, ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, initBlocked.StatusCode);

            using var initAllowed = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Post, "/api/v1/uploads/init", devToken, "10.10.2.3",
                new { feedId = devFeedId, fileName = "app.exe", expectedSizeBytes = 10 }, ct: ct);
            Assert.Equal(HttpStatusCode.Created, initAllowed.StatusCode);
            var uploadId = (await initAllowed.Content.ReadFromJsonAsync<JsonElement>(ct))
                .GetProperty("uploadId").GetGuid();

            using var partBlockedReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/uploads/{uploadId}/parts/1");
            partBlockedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devToken);
            partBlockedReq.Headers.Add(TestIpHeader, "203.0.113.5");
            partBlockedReq.Content = new ByteArrayContent("0123456789"u8.ToArray());
            using var partBlocked = await tokenClient.SendAsync(partBlockedReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, partBlocked.StatusCode);

            // Appending ?feedId=<random-guid> must not bypass upload-session CIDR enforcement.
            var bogusFeedId = Guid.CreateVersion7();
            using var statusSpoofBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Get, $"/api/v1/uploads/{uploadId}?feedId={bogusFeedId}",
                devToken, "203.0.113.5", ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, statusSpoofBlocked.StatusCode);

            using var partSpoofReq = new HttpRequestMessage(
                HttpMethod.Put, $"/api/v1/uploads/{uploadId}/parts/1?feedId={bogusFeedId}");
            partSpoofReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", devToken);
            partSpoofReq.Headers.Add(TestIpHeader, "203.0.113.5");
            partSpoofReq.Content = new ByteArrayContent("0123456789"u8.ToArray());
            using var partSpoofBlocked = await tokenClient.SendAsync(partSpoofReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, partSpoofBlocked.StatusCode);

            using var completeSpoofBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Post, $"/api/v1/uploads/{uploadId}/complete?feedId={bogusFeedId}",
                devToken, "203.0.113.5", new { }, ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, completeSpoofBlocked.StatusCode);

            using var abortSpoofBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Delete, $"/api/v1/uploads/{uploadId}?feedId={bogusFeedId}",
                devToken, "203.0.113.5", ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, abortSpoofBlocked.StatusCode);

            using var analyzeBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Post, $"/api/v1/uploads/blobs/{new string('b', 64)}/analyze?feedId={devFeedId}",
                devToken, "203.0.113.5", ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, analyzeBlocked.StatusCode);

            // 4. Promotion checks BOTH target feed (body) and source feed (route).
            using var promoteTargetBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Post, "/api/v1/feeds/cidr-dev/packages/Contoso.App/versions/1.0.0/promote",
                prodToken, "10.10.1.5",
                new { targetFeedSlug = "cidr-prod" },
                extraHeaders: new Dictionary<string, string> { ["X-WingKitty-Source-Token"] = devToken },
                ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, promoteTargetBlocked.StatusCode);
            Assert.Contains("target feed", await promoteTargetBlocked.Content.ReadAsStringAsync(ct),
                StringComparison.OrdinalIgnoreCase);

            using var promoteSourceBlocked = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Post, "/api/v1/feeds/cidr-dev/packages/Contoso.App/versions/1.0.0/promote",
                prodToken, "10.20.1.5",
                new { targetFeedSlug = "cidr-prod" },
                extraHeaders: new Dictionary<string, string> { ["X-WingKitty-Source-Token"] = devToken },
                ct: ct);
            Assert.Equal(HttpStatusCode.Forbidden, promoteSourceBlocked.StatusCode);
            Assert.Contains("source feed", await promoteSourceBlocked.Content.ReadAsStringAsync(ct),
                StringComparison.OrdinalIgnoreCase);

            // 5. Updating feed AllowedCidrs immediately invalidates both slug & ID CIDR caches.
            var updateResp = await adminClient.PutAsJsonAsync(
                "/api/v1/feeds/cidr-dev",
                new
                {
                    displayName = "CIDR Dev",
                    description = "Dev feed",
                    authMode = "UrlToken",
                    deliveryMode = "Proxied",
                    allowAnonymousCatalog = false,
                    allowedCidrs = ExpandedDevCidrs,
                },
                ct);
            Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);

            using var getAfterUpdate = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Get, "/api/v1/feeds/cidr-dev", devToken, "203.0.113.5", ct: ct);
            Assert.Equal(HttpStatusCode.OK, getAfterUpdate.StatusCode);

            using var initAfterUpdate = await SendTokenRequestAsync(
                tokenClient, HttpMethod.Post, "/api/v1/uploads/init", devToken, "203.0.113.5",
                new { feedId = devFeedId, fileName = "app2.exe", expectedSizeBytes = 10 }, ct: ct);
            Assert.Equal(HttpStatusCode.Created, initAfterUpdate.StatusCode);
        }
        finally
        {
            if (Directory.Exists(tempBlobs))
                Directory.Delete(tempBlobs, recursive: true);
        }
    }

    private static async Task<Guid> CreateFeedAsync(HttpClient adminClient, object payload, CancellationToken ct)
    {
        var resp = await adminClient.PostAsJsonAsync("/api/v1/feeds", payload, ct);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return json.GetProperty("id").GetGuid();
    }

    private static async Task<string> CreateFeedTokenAsync(
        HttpClient adminClient,
        string feedSlug,
        string name,
        string[] scopes,
        CancellationToken ct)
    {
        var resp = await adminClient.PostAsJsonAsync(
            $"/api/v1/feeds/{feedSlug}/tokens",
            new { name, scopes },
            ct);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return json.GetProperty("rawToken").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendTokenRequestAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        string token,
        string clientIp,
        object? jsonBody = null,
        Dictionary<string, string>? extraHeaders = null,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add(TestIpHeader, clientIp);
        if (extraHeaders is not null)
        {
            foreach (var (k, v) in extraHeaders)
                req.Headers.Add(k, v);
        }

        if (jsonBody is not null)
            req.Content = JsonContent.Create(jsonBody);

        return await client.SendAsync(req, ct);
    }

    private sealed class CidrTestWebApplicationFactory(string connectionString, string localBlobsPath)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("WingKitty:BackgroundJobs:Enabled", "false");
            builder.UseSetting("WingKitty:Logging:DisableNLog", "true");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["WingKitty:Database:ConnectionString"] = connectionString,
                    ["WingKitty:Database:AutoMigrate"] = "true",
                    ["WingKitty:Storage:Provider"] = "Local",
                    ["WingKitty:Storage:LocalPath"] = localBlobsPath,
                    ["WingKitty:PublicBaseUrl"] = "http://localhost",
                    ["WingKitty:Notifications:AllowPrivateNetworkWebhooks"] = "true",
                });
            });
            builder.ConfigureServices(services =>
            {
                services.AddTransient<IStartupFilter, TestClientIpStartupFilter>();
            });
        }
    }

    private sealed class TestClientIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(async (ctx, nextMiddleware) =>
                {
                    var rawIp = ctx.Request.Headers[TestIpHeader].FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(rawIp) && IPAddress.TryParse(rawIp, out var parsed))
                        ctx.Connection.RemoteIpAddress = parsed;

                    await nextMiddleware();
                });
                next(app);
            };
    }
}
