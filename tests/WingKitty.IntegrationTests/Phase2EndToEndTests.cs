using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Testcontainers.PostgreSql;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using Xunit;

namespace WingKitty.IntegrationTests;

public sealed class Phase2EndToEndTests
{
    private static readonly string[] SelfMemberSlugs = ["company-all"];
    private static readonly string[] ValidMemberSlugs = ["corp-prod", "corp-dev"];
    private static readonly string[] ReorderedMemberSlugs = ["corp-dev", "corp-prod"];
    private static readonly string[] CiPushScopes = ["feed:push", "feed:read"];
    private static readonly string[] SubscribedSecurityEvents = ["package.quarantined", "package.promoted"];

    [Fact]
    public async Task Phase2_VirtualFeedsRepackageCiPushFourEyesPromotionAuditAndNotifications_WorkOnPg18()
    {
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable("WINGKITTY_RUN_CONTAINER_TESTS"), "true",
                StringComparison.OrdinalIgnoreCase),
            "Set WINGKITTY_RUN_CONTAINER_TESTS=true with a running Podman/Docker engine to execute PostgreSQL 18 Testcontainers tests.");

        var ct = TestContext.Current.CancellationToken;
        var tempBlobs = Path.Combine(Path.GetTempPath(), $"wk-p2-blobs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBlobs);

        try
        {
            await using var pg = new PostgreSqlBuilder("postgres:18-alpine")
                .WithDatabase("wingkitty_p2")
                .WithUsername("wingkitty")
                .WithPassword("wingkitty")
                .Build();
            await pg.StartAsync(ct);

            await using var factory = new PgWebApplicationFactory(pg.GetConnectionString(), tempBlobs);
            using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
            });

            // 1. Setup initial SuperAdmin
            var setupResp = await adminClient.PostAsJsonAsync(
                "/api/v1/auth/setup",
                new
                {
                    username = "admin", password = "SuperSecretPassword123!", email = "admin@corp.local",
                    displayName = "Admin"
                },
                ct);
            Assert.Equal(HttpStatusCode.Created, setupResp.StatusCode);

            // 2. Create dev (Hosted), prod (Hosted + 4-Eyes + Immutable), and all (Virtual)
            var devFeed = await CreateFeedAsync(adminClient, new
            {
                slug = "corp-dev",
                displayName = "Corp Dev",
                feedType = "Hosted",
                authMode = "InternalPublic",
                deliveryMode = "Proxied",
            }, ct);
            var devFeedId = devFeed.GetProperty("id").GetGuid();

            var prodFeed = await CreateFeedAsync(adminClient, new
            {
                slug = "corp-prod",
                displayName = "Corp Prod",
                feedType = "Hosted",
                authMode = "InternalPublic",
                deliveryMode = "Proxied",
                requireFourEyesApproval = true,
                isImmutable = true,
            }, ct);
            var prodFeedId = prodFeed.GetProperty("id").GetGuid();

            await CreateFeedAsync(adminClient, new
            {
                slug = "company-all",
                displayName = "Company All",
                feedType = "Virtual",
                authMode = "InternalPublic",
                deliveryMode = "Proxied",
            }, ct);

            // 3. Configure Virtual Feed members (prod priority 1, dev priority 2) + reject self-reference
            var badMembers = await adminClient.PutAsJsonAsync(
                "/api/v1/feeds/company-all/members",
                new { targetFeedSlugs = SelfMemberSlugs },
                ct);
            Assert.Equal(HttpStatusCode.BadRequest, badMembers.StatusCode);

            var setMembers = await adminClient.PutAsJsonAsync(
                "/api/v1/feeds/company-all/members",
                new { targetFeedSlugs = ValidMemberSlugs },
                ct);
            Assert.Equal(HttpStatusCode.OK, setMembers.StatusCode);

            // Reordering existing virtual feed members must not crash EF Core composite-key tracking.
            var reorderMembers = await adminClient.PutAsJsonAsync(
                "/api/v1/feeds/company-all/members",
                new { targetFeedSlugs = ReorderedMemberSlugs },
                ct);
            Assert.Equal(HttpStatusCode.OK, reorderMembers.StatusCode);
            var restoreMembers = await adminClient.PutAsJsonAsync(
                "/api/v1/feeds/company-all/members",
                new { targetFeedSlugs = ValidMemberSlugs },
                ct);
            Assert.Equal(HttpStatusCode.OK, restoreMembers.StatusCode);

            var topoResp = await adminClient.GetAsync("/api/v1/feeds/topology", ct);
            Assert.Equal(HttpStatusCode.OK, topoResp.StatusCode);
            var topoJson = await topoResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(2, topoJson.GetProperty("edges").GetArrayLength());

            // 4. Issue CI push token on dev & upload MSI + MST + push via Bearer token (no cookies!)
            var tokResp = await adminClient.PostAsJsonAsync(
                "/api/v1/feeds/corp-dev/tokens",
                new { name = "ci-builder", scopes = CiPushScopes },
                ct);
            Assert.Equal(HttpStatusCode.Created, tokResp.StatusCode);
            var ciToken =
                (await tokResp.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("rawToken").GetString()!;

            using var ciClient = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            ciClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ciToken);

            var msiSha = await UploadBlobAsync(ciClient, devFeedId, "ContosoApp.msi", "FAKE-MSI-CONTENT"u8.ToArray(),
                ct);
            var mstSha = await UploadBlobAsync(ciClient, devFeedId, "CorpCustom.mst", "FAKE-MST-CONTENT"u8.ToArray(),
                ct);

            var pushResp = await ciClient.PostAsJsonAsync(
                "/api/v1/feeds/corp-dev/push",
                new
                {
                    blobSha256 = msiSha,
                    primaryFileName = "ContosoApp.msi",
                    transforms = new[] { new { blobSha256 = mstSha, relativePath = "CorpCustom.mst" } },
                    packageIdentifier = "Contoso.RepackagedApp",
                    packageVersion = "1.0.0",
                    packageName = "Contoso Repackaged App",
                    publisher = "Contoso",
                    license = "Proprietary",
                    shortDescription = "Repackaged MSI+MST test app",
                    architecture = "x64",
                    publishImmediately = true,
                },
                ct);
            Assert.Equal(HttpStatusCode.Created, pushResp.StatusCode);
            var pushedJson = await pushResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("Published", pushedJson.GetProperty("status").GetString());
            Assert.Equal("zip", pushedJson.GetProperty("installers")[0].GetProperty("installerType").GetString());
            Assert.Equal("msi", pushedJson.GetProperty("installers")[0].GetProperty("nestedInstallerType").GetString());

            // 5. Verify Virtual Feed serves the package over WinGet REST /manifestSearch
            using (var searchReq = new StringContent(
                       "{\"Query\":{\"KeyWord\":\"Repackaged\",\"MatchType\":\"Substring\"}}",
                       Encoding.UTF8,
                       "application/json"))
            {
                var searchResp = await ciClient.PostAsync("/s/company-all/api/manifestSearch", searchReq, ct);
                Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
                Assert.True(searchResp.Headers.Contains("Version"));
                var search = WinGetJsonSerializer.Deserialize<ManifestSearchResponse>(
                    await searchResp.Content.ReadAsStringAsync(ct));
                Assert.NotNull(search);
                Assert.Single(search.Data);
                Assert.Equal("Contoso.RepackagedApp", search.Data[0].PackageIdentifier);
            }

            // 6. Promote dev -> prod (4-Eyes feed -> PendingApproval)
            var promoteResp = await adminClient.PostAsJsonAsync(
                "/api/v1/feeds/corp-dev/packages/Contoso.RepackagedApp/versions/1.0.0/promote",
                new { targetFeedSlug = "corp-prod", comment = "Ready for production" },
                ct);
            Assert.Equal(HttpStatusCode.Created, promoteResp.StatusCode);
            var promotedJson = await promoteResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("PendingApproval", promotedJson.GetProperty("status").GetString());

            // Admin cannot self-approve on 4-Eyes feed
            var selfApprove = await adminClient.PostAsJsonAsync(
                "/api/v1/feeds/corp-prod/packages/Contoso.RepackagedApp/versions/1.0.0/status",
                new { targetStatus = "Published", comment = "Self" },
                ct);
            Assert.Equal(HttpStatusCode.Conflict, selfApprove.StatusCode);

            // Create second reviewer with Approver role on corp-prod
            var reviewerResp = await adminClient.PostAsJsonAsync(
                "/api/v1/rbac/users",
                new
                {
                    username = "reviewer", password = "ReviewerPassword123!", email = "rev@corp.local",
                    displayName = "Reviewer"
                },
                ct);
            Assert.Equal(HttpStatusCode.Created, reviewerResp.StatusCode);
            var reviewerId = (await reviewerResp.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id")
                .GetGuid();

            var rolesResp = await adminClient.GetFromJsonAsync<JsonElement>("/api/v1/rbac/roles", ct);
            var approverRoleId = rolesResp.EnumerateArray()
                .First(r => r.GetProperty("name").GetString() == "Approver")
                .GetProperty("id")
                .GetGuid();

            var bindResp = await adminClient.PostAsJsonAsync(
                "/api/v1/rbac/bindings",
                new { roleId = approverRoleId, userId = reviewerId, scopeType = "Feed", feedId = prodFeedId },
                ct);
            Assert.Equal(HttpStatusCode.Created, bindResp.StatusCode);

            using var reviewerClient = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
            });
            var loginRev = await reviewerClient.PostAsJsonAsync(
                "/api/v1/auth/login",
                new { username = "reviewer", password = "ReviewerPassword123!" },
                ct);
            Assert.Equal(HttpStatusCode.OK, loginRev.StatusCode);

            // Reviewer checks approvals queue & approves
            var queue = await reviewerClient.GetFromJsonAsync<JsonElement>("/api/v1/approvals", ct);
            Assert.Equal(1, queue.GetArrayLength());

            var approveResp = await reviewerClient.PostAsJsonAsync(
                "/api/v1/feeds/corp-prod/packages/Contoso.RepackagedApp/versions/1.0.0/status",
                new { targetStatus = "Published", comment = "LGTM" },
                ct);
            Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);

            // 7. Immutable prod blocks deleting published version, allows quarantine, AND still blocks delete after quarantine
            var deleteImm = await adminClient.DeleteAsync(
                "/api/v1/feeds/corp-prod/packages/Contoso.RepackagedApp/versions/1.0.0", ct);
            Assert.Equal(HttpStatusCode.Conflict, deleteImm.StatusCode);

            var quarantineResp = await adminClient.PostAsJsonAsync(
                "/api/v1/feeds/corp-prod/packages/Contoso.RepackagedApp/versions/1.0.0/status",
                new { targetStatus = "Quarantined", comment = "CVE-2026-99999" },
                ct);
            Assert.Equal(HttpStatusCode.OK, quarantineResp.StatusCode);

            var deleteAfterQuarantine = await adminClient.DeleteAsync(
                "/api/v1/feeds/corp-prod/packages/Contoso.RepackagedApp/versions/1.0.0", ct);
            Assert.Equal(HttpStatusCode.Conflict, deleteAfterQuarantine.StatusCode);

            // Analyze endpoint requires feedId (no unscoped CAS IDOR)
            var unscopedAnalyze = await adminClient.PostAsync($"/api/v1/uploads/blobs/{msiSha}/analyze", null, ct);
            Assert.Equal(HttpStatusCode.BadRequest, unscopedAnalyze.StatusCode);

            // 8. Seal signed audit checkpoint & verify SHA-512 hash-chain + PQC/ECDSA signature + Syslog export
            var cpResp = await adminClient.PostAsync("/api/v1/audit/checkpoints", null, ct);
            Assert.Equal(HttpStatusCode.Created, cpResp.StatusCode);

            var verifyResp = await adminClient.PostAsync("/api/v1/audit/verify", null, ct);
            Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
            var verifyJson = await verifyResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.True(verifyJson.GetProperty("isValid").GetBoolean());
            Assert.True(verifyJson.GetProperty("checkedEvents").GetInt32() >= 5);
            Assert.Equal(1, verifyJson.GetProperty("checkedCheckpoints").GetInt32());

            var syslogText = await adminClient.GetStringAsync("/api/v1/audit/export?format=syslog", ct);
            Assert.Contains("<134>1 ", syslogText, StringComparison.Ordinal);

            var jwksResp = await adminClient.GetAsync("/.well-known/jwks.json", ct);
            Assert.Equal(HttpStatusCode.OK, jwksResp.StatusCode);
            var jwksJson = await jwksResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.True(jwksJson.GetProperty("keys").GetArrayLength() >= 1);
            var firstJwk = jwksJson.GetProperty("keys")[0];
            Assert.True(firstJwk.TryGetProperty("kty", out var ktyProp) && !string.IsNullOrEmpty(ktyProp.GetString()));

            // 9. Notification rule CRUD + secret masking + second audit checkpoint verification
            var ruleResp = await adminClient.PostAsJsonAsync(
                "/api/v1/notifications/rules",
                new
                {
                    name = "Zulip SecOps",
                    provider = "slack",
                    config = new Dictionary<string, string>
                    {
                        ["webhookUrl"] = "https://zulip.corp.local/api/v1/external/slack_incoming?api_key=secret123",
                        ["channel"] = "#secops",
                    },
                    subscribedEvents = SubscribedSecurityEvents,
                    enabled = true,
                },
                ct);
            Assert.Equal(HttpStatusCode.Created, ruleResp.StatusCode);
            var ruleJson = await ruleResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("••••••••", ruleJson.GetProperty("config").GetProperty("webhookUrl").GetString());

            // Seal a second checkpoint covering the new notification rule audit event & re-verify entire chain!
            var cp2Resp = await adminClient.PostAsync("/api/v1/audit/checkpoints", null, ct);
            Assert.Equal(HttpStatusCode.Created, cp2Resp.StatusCode);

            var verify2Resp = await adminClient.PostAsync("/api/v1/audit/verify", null, ct);
            Assert.Equal(HttpStatusCode.OK, verify2Resp.StatusCode);
            var verify2Json = await verify2Resp.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.True(verify2Json.GetProperty("isValid").GetBoolean());
            Assert.Equal(2, verify2Json.GetProperty("checkedCheckpoints").GetInt32());
        }
        finally
        {
            if (Directory.Exists(tempBlobs))
                Directory.Delete(tempBlobs, recursive: true);
        }
    }

    private static async Task<JsonElement> CreateFeedAsync(HttpClient client, object payload, CancellationToken ct)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/feeds", payload, ct);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private static async Task<string> UploadBlobAsync(
        HttpClient client,
        Guid feedId,
        string fileName,
        byte[] bytes,
        CancellationToken ct)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var initResp = await client.PostAsJsonAsync(
            "/api/v1/uploads/init",
            new { feedId, fileName, contentType = "application/octet-stream", expectedSizeBytes = bytes.Length },
            ct);
        Assert.Equal(HttpStatusCode.Created, initResp.StatusCode);
        var uploadId = (await initResp.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("uploadId").GetGuid();

        using var content = new ByteArrayContent(bytes);
        var partResp = await client.PutAsync($"/api/v1/uploads/{uploadId}/parts/1", content, ct);
        Assert.Equal(HttpStatusCode.OK, partResp.StatusCode);

        var completeResp = await client.PostAsJsonAsync(
            $"/api/v1/uploads/{uploadId}/complete",
            new { expectedSha256 = sha },
            ct);
        Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);
        return sha;
    }

    private sealed class PgWebApplicationFactory(string connectionString, string localBlobsPath)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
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
