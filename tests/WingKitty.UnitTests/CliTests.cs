using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WingKitty.Analyzers;
using WingKitty.Cli;
using Xunit;

namespace WingKitty.UnitTests;

public sealed class CliTests
{
    [Fact]
    public async Task VersionCommand_PrintsCliVersionAndSupportedApiVersions()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliApplication.RunAsync(
            ["version"], stdout, stderr, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Contains("wingkitty ", stdout.ToString());
        Assert.Contains("Supported WinGet API versions:", stdout.ToString());
        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public async Task AnalyzeCommand_ValidZip_EmitsPureJsonAndExits2WhenRequireSignedFails()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempZip = CreateTempZipWithDummyExe();
        try
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var exit = await CliApplication.RunAsync(["analyze", tempZip, "--json"], stdout, stderr,
                cancellationToken: ct);

            Assert.Equal(0, exit);
            Assert.Empty(stderr.ToString());
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal("zip", doc.RootElement.GetProperty("detectedInstallerType").GetString());

            using var stdoutSigned = new StringWriter();
            using var stderrSigned = new StringWriter();
            var exitSigned = await CliApplication.RunAsync(
                ["analyze", tempZip, "--json", "--require-signed"], stdoutSigned, stderrSigned, cancellationToken: ct);

            Assert.Equal(2, exitSigned);
            Assert.Contains("--require-signed", stderrSigned.ToString());
            using var doc2 = JsonDocument.Parse(stdoutSigned.ToString());
            Assert.Equal("zip", doc2.RootElement.GetProperty("detectedInstallerType").GetString());
        }
        finally
        {
            File.Delete(tempZip);
        }
    }

    [Fact]
    public async Task AnalyzeCommand_MissingEmptyAndUnsupportedFiles_ReturnExit1()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var emptyExe = Path.Combine(dir, "empty.exe");
            await File.WriteAllBytesAsync(emptyExe, [], ct);

            var txtFile = Path.Combine(dir, "readme.txt");
            await File.WriteAllTextAsync(txtFile, "not an installer", ct);

            var (exitMissing, _, errMissing) = await RunCliAsync(["analyze", Path.Combine(dir, "nope.msi")], ct);
            Assert.Equal(1, exitMissing);
            Assert.Contains("File not found", errMissing);

            var (exitEmpty, _, errEmpty) = await RunCliAsync(["analyze", emptyExe], ct);
            Assert.Equal(1, exitEmpty);
            Assert.Contains("empty (0 bytes)", errEmpty);

            var (exitTxt, _, errTxt) = await RunCliAsync(["analyze", txtFile], ct);
            Assert.Equal(1, exitTxt);
            Assert.Contains("Unsupported file extension", errTxt);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task PushCommand_UpfrontValidations_FailBeforeMakingNetworkCalls()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var msi = Path.Combine(dir, "app.msi");
            var exe = Path.Combine(dir, "app.exe");
            var mst = Path.Combine(dir, "corp.mst");
            var subDir = Path.Combine(dir, "sub");
            Directory.CreateDirectory(subDir);
            var dupMst = Path.Combine(subDir, "corp.mst");
            var yaml = Path.Combine(dir, "manifest.yaml");
            var emptyMsi = Path.Combine(dir, "empty.msi");

            await File.WriteAllBytesAsync(msi, "msi-bytes"u8.ToArray(), ct);
            await File.WriteAllBytesAsync(exe, "exe-bytes"u8.ToArray(), ct);
            await File.WriteAllBytesAsync(mst, "mst-bytes"u8.ToArray(), ct);
            await File.WriteAllBytesAsync(dupMst, "mst-bytes-2"u8.ToArray(), ct);
            await File.WriteAllTextAsync(yaml, "PackageIdentifier: Contoso.App\n", ct);
            await File.WriteAllBytesAsync(emptyMsi, [], ct);

            var (e1, _, err1) = await RunCliAsync(
                ["push", "--server", "https://wk.local", "--token", "tok", "--feed", "dev"], ct);
            Assert.Equal(1, e1);
            Assert.Contains("either an installer <file> or --yaml", err1);

            var (e2, _, err2) = await RunCliAsync(
                [
                    "push", msi, "--server", "https://wk.local", "--token", "tok", "--feed", "dev", "--yaml", yaml,
                    "--mst", mst
                ],
                ct);
            Assert.Equal(1, e2);
            Assert.Contains("cannot be combined with --yaml", err2);

            var (e3, _, err3) = await RunCliAsync(
                ["push", exe, "--server", "https://wk.local", "--token", "tok", "--feed", "dev", "--mst", mst], ct);
            Assert.Equal(1, e3);
            Assert.Contains("require an .msi installer", err3);

            var (e4, _, err4) = await RunCliAsync(
                ["push", msi, "--server", "https://wk.local", "--token", "tok", "--feed", "dev", "--mst", exe], ct);
            Assert.Equal(1, e4);
            Assert.Contains("must have a .mst extension", err4);

            var (e5, _, err5) = await RunCliAsync(
                [
                    "push", msi, "--server", "https://wk.local", "--token", "tok", "--feed", "dev", "--mst", mst,
                    "--mst", dupMst
                ],
                ct);
            Assert.Equal(1, e5);
            Assert.Contains("Duplicate file name", err5);

            var (e6, _, err6) = await RunCliAsync(
                ["push", emptyMsi, "--server", "https://wk.local", "--token", "tok", "--feed", "dev"], ct);
            Assert.Equal(1, e6);
            Assert.Contains("empty (0 bytes)", err6);

            var (e7, _, err7) = await RunCliAsync(
                ["push", msi, "--server", "https://wk.local", "--token", "tok", "--feed", "dev", "--arch", "sparc64"],
                ct);
            Assert.NotEqual(0, e7);
            Assert.Contains("sparc64", err7);

            var (e8, _, err8) = await RunCliAsync(
                ["push", msi, "--server", "https://wk.local", "--token", "tok", "--feed", "dev", "--scope", "global"],
                ct);
            Assert.NotEqual(0, e8);
            Assert.Contains("global", err8);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task PromoteCommand_SameSourceAndTarget_ReturnsExit1()
    {
        var (exit, _, err) = await RunCliAsync(
            [
                "promote",
                "--server", "https://wk.local",
                "--token", "tok",
                "--from", "corp-dev",
                "--to", "CORP-DEV",
                "--id", "Contoso.App",
                "--version", "1.0.0",
            ],
            TestContext.Current.CancellationToken);

        Assert.Equal(1, exit);
        Assert.Contains("must be different", err);
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("ftp://winget.corp.local")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://winget.corp.local?foo=bar")]
    [InlineData("https://winget.corp.local#frag")]
    public void ApiClient_InvalidServerUrl_ThrowsArgumentException(string url)
    {
        Assert.Throws<ArgumentException>(() => new WingKittyApiClient(url, "wk_test_token"));
    }

    [Fact]
    public void ApiClient_ValidServerUrl_TrimsAndWarnsOnlyOnNonLoopbackHttp()
    {
        using var httpWarn = new StringWriter();
        using var nonLoopback = new WingKittyApiClient(
            "  http://winget.corp.local/sub  ", "wk_tok", progressWriter: httpWarn);
        Assert.Equal(new Uri("http://winget.corp.local/sub/"), nonLoopback.BaseUri);
        Assert.Contains("unencrypted HTTP", httpWarn.ToString());

        using var loopbackWarn = new StringWriter();
        using var loopback = new WingKittyApiClient("http://127.0.0.1:5080", "wk_tok", progressWriter: loopbackWarn);
        Assert.Empty(loopbackWarn.ToString());

        Assert.Throws<ArgumentException>(() => new WingKittyApiClient("https://wk.local", "bad\ntoken"));
    }

    [Fact]
    public void ApiClient_ComputeChunkPlan_HandlesSmallMultiPartScalingAndOverflowProtection()
    {
        Assert.Equal((8 * 1024 * 1024, 1), WingKittyApiClient.ComputeChunkPlan(1, 32 * 1024 * 1024));
        Assert.Equal((8 * 1024 * 1024, 1), WingKittyApiClient.ComputeChunkPlan(8 * 1024 * 1024, 32 * 1024 * 1024));
        Assert.Equal(
            (8 * 1024 * 1024, 2),
            WingKittyApiClient.ComputeChunkPlan((8 * 1024 * 1024) + 1, 32 * 1024 * 1024));

        // 100 GiB with 64 MiB server limit scales chunk size above 8 MiB to stay under 10,000 parts.
        var (scaledChunk, scaledParts) = WingKittyApiClient.ComputeChunkPlan(
            100L * 1024 * 1024 * 1024,
            64L * 1024 * 1024);
        Assert.True(scaledChunk > 8 * 1024 * 1024);
        Assert.True(scaledParts <= WingKittyApiClient.MaxParts);

        // Huge file with a small server max chunk (1 MiB) must throw cleanly without int overflow.
        Assert.Throws<InvalidOperationException>(() =>
            WingKittyApiClient.ComputeChunkPlan(3L * 1024 * 1024 * 1024 * 1024, 1024L * 1024));
    }

    [Fact]
    public async Task PushCommand_MockedApi_WritesProgressToStderrAndPureJsonToStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var payloadBytes = new byte[2 * 1024 * 1024 + 123];
            RandomNumberGenerator.Fill(payloadBytes);
            var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
            var filePath = Path.Combine(dir, "ContosoSetup.exe");
            await File.WriteAllBytesAsync(filePath, payloadBytes, ct);

            var feedId = Guid.NewGuid();
            var uploadId = Guid.NewGuid();
            var partsReceived = new List<(int Part, int Length)>();
            string? capturedPushBody = null;

            using var handler = new StubHttpMessageHandler(async (req, reqCt) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (req.Method == HttpMethod.Get && path == "/api/v1/feeds/corp-dev")
                    return JsonResponse(HttpStatusCode.OK, new { id = feedId, slug = "corp-dev" });

                if (req.Method == HttpMethod.Post && path == "/api/v1/uploads/init")
                {
                    return JsonResponse(HttpStatusCode.Created, new
                    {
                        uploadId,
                        maxChunkSizeBytes = 1024L * 1024L,
                    });
                }

                if (req.Method == HttpMethod.Put &&
                    path.StartsWith($"/api/v1/uploads/{uploadId}/parts/", StringComparison.Ordinal))
                {
                    var partNum = int.Parse(path.Split('/')[^1], CultureInfo.InvariantCulture);
                    var bytes = await req.Content!.ReadAsByteArrayAsync(reqCt);
                    partsReceived.Add((partNum, bytes.Length));
                    return JsonResponse(HttpStatusCode.OK, new { partNumber = partNum, sizeBytes = bytes.Length });
                }

                if (req.Method == HttpMethod.Post && path == $"/api/v1/uploads/{uploadId}/complete")
                    return JsonResponse(HttpStatusCode.OK, new { sha256 = expectedSha });

                if (req.Method == HttpMethod.Post && path == "/api/v1/feeds/corp-dev/push")
                {
                    capturedPushBody = await req.Content!.ReadAsStringAsync(reqCt);
                    return JsonResponse(HttpStatusCode.Created, new
                    {
                        packageIdentifier = "Contoso.Setup",
                        version = "2.1.0",
                        status = "Published",
                    });
                }

                return JsonResponse(
                    HttpStatusCode.NotFound,
                    new { code = "not_found", message = $"Unexpected {req.Method} {path}" });
            });

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var exit = await CliApplication.RunAsync(
                [
                    "push", filePath,
                    "--server", "https://winget.corp.local",
                    "--feed", "corp-dev",
                    "--token", "wk_push_tok",
                    "--id", "Contoso.Setup",
                    "--version", "2.1.0",
                    "--tag", "corporate",
                    "--tag", "desktop",
                    "--product-code", "{11111111-1111-1111-1111-111111111111}",
                ],
                stdout,
                stderr,
                (server, token, progress) => new WingKittyApiClient(server, token, handler, progress),
                ct);

            Assert.Equal(0, exit);
            // 2 MiB + 123 bytes with 1 MiB server max chunk => 3 parts.
            Assert.Equal(3, partsReceived.Count);
            Assert.Equal(payloadBytes.Length, partsReceived.Sum(p => p.Length));

            // Stdout must be strictly pure JSON (jq-compatible).
            using var outDoc = JsonDocument.Parse(stdout.ToString());
            Assert.Equal("Contoso.Setup", outDoc.RootElement.GetProperty("packageIdentifier").GetString());
            Assert.Equal("Published", outDoc.RootElement.GetProperty("status").GetString());

            // Progress must be on stderr, never stdout.
            var errText = stderr.ToString();
            Assert.Contains("Uploading installer 'ContosoSetup.exe'...", errText);
            Assert.Contains("part 1/3", errText);
            Assert.Contains("part 3/3", errText);

            // Verify tags and productCode reached the push payload.
            Assert.NotNull(capturedPushBody);
            using var pushDoc = JsonDocument.Parse(capturedPushBody!);
            Assert.Equal(expectedSha, pushDoc.RootElement.GetProperty("blobSha256").GetString());
            Assert.Equal(
                "{11111111-1111-1111-1111-111111111111}",
                pushDoc.RootElement.GetProperty("productCode").GetString());
            Assert.Equal(2, pushDoc.RootElement.GetProperty("tags").GetArrayLength());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task PushCommand_ServerError_AbortsUploadAndPrintsCleanErrorWithoutStackTrace()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var filePath = Path.Combine(dir, "fail.exe");
            await File.WriteAllBytesAsync(filePath, "dummy-bytes"u8.ToArray(), ct);

            var uploadId = Guid.NewGuid();
            var abortCalled = false;

            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (req.Method == HttpMethod.Post && path == "/api/v1/uploads/init")
                {
                    return Task.FromResult(JsonResponse(
                        HttpStatusCode.Created,
                        new { uploadId, maxChunkSizeBytes = 8 * 1024 * 1024 }));
                }

                if (req.Method == HttpMethod.Put && path.Contains("/parts/"))
                {
                    return Task.FromResult(JsonResponse(HttpStatusCode.Forbidden, new
                    {
                        code = "cidr_blocked",
                        message = "Client IP address is not in the feed's allowed CIDR list.",
                    }));
                }

                if (req.Method == HttpMethod.Delete && path == $"/api/v1/uploads/{uploadId}")
                {
                    abortCalled = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var exit = await CliApplication.RunAsync(
                [
                    "push", filePath,
                    "--server", "https://winget.corp.local",
                    "--feed", "corp-dev",
                    "--feed-id", Guid.NewGuid().ToString(),
                    "--token", "wk_tok",
                ],
                stdout,
                stderr,
                (server, token, progress) => new WingKittyApiClient(server, token, handler, progress),
                ct);

            Assert.Equal(1, exit);
            Assert.True(abortCalled);
            Assert.Empty(stdout.ToString());
            var errText = stderr.ToString();
            Assert.Contains("[cidr_blocked] Client IP address is not in the feed's allowed CIDR list.", errText);
            Assert.DoesNotContain("Unhandled exception:", errText);
            Assert.DoesNotContain("   at WingKitty.Cli", errText);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task PromoteCommand_MockedApi_SendsSourceTokenOnlyInHeaderNeverInBody()
    {
        var ct = TestContext.Current.CancellationToken;
        string? capturedHeader = null;
        string? capturedBody = null;

        using var handler = new StubHttpMessageHandler(async (req, reqCt) =>
        {
            capturedHeader = req.Headers.TryGetValues("X-WingKitty-Source-Token", out var vals)
                ? vals.FirstOrDefault()
                : null;
            capturedBody = await req.Content!.ReadAsStringAsync(reqCt);

            return JsonResponse(HttpStatusCode.Created, new
            {
                packageIdentifier = "Contoso.App",
                version = "1.0.0",
                status = "PendingApproval",
            });
        });

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliApplication.RunAsync(
            [
                "promote",
                "--server", "https://winget.corp.local",
                "--from", "corp-dev",
                "--to", "corp-prod",
                "--id", "Contoso.App",
                "--version", "1.0.0",
                "--token", "wk_prod_promote",
                "--source-token", "wk_dev_read_secret",
                "--comment", "Release Q4",
            ],
            stdout,
            stderr,
            (server, token, progress) => new WingKittyApiClient(server, token, handler, progress),
            ct);

        Assert.Equal(0, exit);
        Assert.Equal("wk_dev_read_secret", capturedHeader);
        Assert.NotNull(capturedBody);
        Assert.DoesNotContain("wk_dev_read_secret", capturedBody);
        Assert.Empty(stderr.ToString());

        using var outDoc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal("PendingApproval", outDoc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RunAsync_HandlesCancellationWith130AndHttpTimeoutWith1()
    {
        using var cancelCts = new CancellationTokenSource();
        await cancelCts.CancelAsync();

        using var cancelHandler = new StubHttpMessageHandler((_, reqCt) =>
        {
            reqCt.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var out1 = new StringWriter();
        using var err1 = new StringWriter();
        var cancelExit = await CliApplication.RunAsync(
            [
                "promote", "--server", "https://wk.local", "--token", "tok",
                "--from", "a", "--to", "b", "--id", "Foo.Bar", "--version", "1.0",
            ],
            out1,
            err1,
            (s, t, p) => new WingKittyApiClient(s, t, cancelHandler, p),
            cancelCts.Token);

        Assert.Equal(130, cancelExit);
        Assert.Contains("Cancelled.", err1.ToString());

        using var timeoutHandler = new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Request timed out", new TimeoutException("HttpClient.Timeout elapsed")));

        using var out2 = new StringWriter();
        using var err2 = new StringWriter();
        var timeoutExit = await CliApplication.RunAsync(
            [
                "promote", "--server", "https://wk.local", "--token", "tok",
                "--from", "a", "--to", "b", "--id", "Foo.Bar", "--version", "1.0",
            ],
            out2,
            err2,
            (s, t, p) => new WingKittyApiClient(s, t, timeoutHandler, p),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, timeoutExit);
        Assert.Contains("Request timed out", err2.ToString());
    }

    [Fact]
    public void ValidateRequireSigned_RejectsExpiredAndFutureCertificates()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = new AuthenticodeSignatureInfo(
            IsSigned: true,
            IsCryptographicallyValid: true,
            Subject: "CN=Expired",
            Issuer: "CN=CA",
            Thumbprint: new string('a', 64),
            SignatureAlgorithmOid: "1.2.840.113549.1.1.11",
            DigestAlgorithm: "SHA256",
            IsPostQuantum: false,
            NotBefore: now.AddDays(-60),
            NotAfter: now.AddDays(-1));

        var future = expired with { NotBefore = now.AddHours(2), NotAfter = now.AddDays(30) };
        var valid = expired with { NotBefore = now.AddDays(-1), NotAfter = now.AddDays(30) };

        Assert.Contains("expired", CliApplication.ValidateRequireSigned(expired, now),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not valid until", CliApplication.ValidateRequireSigned(future, now),
            StringComparison.OrdinalIgnoreCase);
        Assert.Null(CliApplication.ValidateRequireSigned(valid, now));
    }

    [Fact]
    public async Task PushCommand_YamlOnly_SkipsFeedIdResolutionRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = CreateTempDir();
        try
        {
            var yamlPath = Path.Combine(dir, "manifest.yaml");
            await File.WriteAllTextAsync(yamlPath, "PackageIdentifier: Contoso.YamlOnly\n", ct);

            var calledUrls = new List<string>();
            using var handler = new StubHttpMessageHandler((req, _) =>
            {
                calledUrls.Add($"{req.Method} {req.RequestUri?.AbsolutePath}");
                return Task.FromResult(JsonResponse(HttpStatusCode.Created,
                    new { packageIdentifier = "Contoso.YamlOnly", version = "1.0.0", status = "Published" }));
            });

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = await CliApplication.RunAsync(
                ["push", "--server", "https://wk.local", "--token", "tok", "--feed", "corp-dev", "--yaml", yamlPath],
                stdout,
                stderr,
                (s, t, p) => new WingKittyApiClient(s, t, handler, p),
                ct);

            Assert.Equal(0, exit);
            Assert.Single(calledUrls);
            Assert.Equal("POST /api/v1/feeds/corp-dev/push", calledUrls[0]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string[] args,
        CancellationToken ct)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = await CliApplication.RunAsync(args, stdout, stderr, cancellationToken: ct);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"wk-cli-ut-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string CreateTempZipWithDummyExe()
    {
        var path = Path.Combine(Path.GetTempPath(), $"wk-cli-ut-{Guid.NewGuid():N}.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("tool.exe");
        using var stream = entry.Open();
        stream.Write("MZ-fake-portable-exe"u8);
        return path;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
