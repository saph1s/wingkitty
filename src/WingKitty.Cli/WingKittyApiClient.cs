using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace WingKitty.Cli;

internal sealed class WingKittyApiClient : IDisposable
{
    private const int ChunkSizeBytes = 8 * 1024 * 1024;
    private const int MaxParts = 10_000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly HttpClient _http;
    private readonly Uri _baseUri;

    public WingKittyApiClient(string serverUrl, string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var trimmedToken = token.Trim();
        if (trimmedToken.Any(c => c is '\r' or '\n' or '\0'))
            throw new ArgumentException("Token contains illegal control characters.", nameof(token));

        var trimmed = serverUrl.TrimEnd('/') + "/";
        _baseUri = new Uri(trimmed, UriKind.Absolute);
        if (_baseUri.Scheme == Uri.UriSchemeHttp && !_baseUri.IsLoopback)
            Console.Error.WriteLine("Warning: Transmitting WingKitty credentials over unencrypted HTTP.");

        var cliVersion = typeof(WingKittyApiClient).Assembly
                             .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                         ?? "0.1.0";
        var safeVersion = cliVersion.Split('+', 2)[0];

        _http = new HttpClient
        {
            BaseAddress = _baseUri,
            Timeout = TimeSpan.FromMinutes(10),
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", trimmedToken);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"WingKitty-CLI/{safeVersion}");
    }

    public async Task<Guid> ResolveFeedIdAsync(string feedSlug, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"api/v1/feeds/{Uri.EscapeDataString(feedSlug)}", ct);
        if (resp.IsSuccessStatusCode)
        {
            var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (doc.TryGetProperty("id", out var idProp))
                return idProp.GetGuid();
        }

        throw new InvalidOperationException(
            $"Unable to resolve feed '{feedSlug}' on {_baseUri}. Ensure the feed exists and the token or feed allows lookup, or pass --feed-id.");
    }

    public async Task<string> UploadFileChunkedAsync(Guid feedId, string filePath, CancellationToken ct)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException($"File not found: {filePath}", filePath);

        var expectedSha256 = await ComputeSha256Async(filePath, ct);

        using var initResp = await _http.PostAsJsonAsync(
            "api/v1/uploads/init",
            new
            {
                feedId,
                fileName = fileInfo.Name,
                contentType = "application/octet-stream",
                expectedSizeBytes = fileInfo.Length,
            },
            ct);
        await EnsureSuccessAsync(initResp, "init upload", ct);

        var initJson = await initResp.Content.ReadFromJsonAsync<JsonElement>(ct);
        var uploadId = initJson.GetProperty("uploadId").GetGuid();
        var maxChunk = initJson.TryGetProperty("maxChunkSizeBytes", out var maxProp)
            ? Math.Max(1024L * 1024L, maxProp.GetInt64())
            : ChunkSizeBytes;
        var chunkSize = (int)Math.Min(maxChunk, Math.Max(ChunkSizeBytes, (fileInfo.Length + MaxParts - 1) / MaxParts));
        var totalParts = Math.Max(1, (int)((fileInfo.Length + chunkSize - 1) / chunkSize));

        if (totalParts > MaxParts)
        {
            await TryAbortUploadAsync(uploadId);
            throw new InvalidOperationException(
                $"File '{fileInfo.Name}' requires {totalParts} chunks, exceeding the server limit of {MaxParts} parts.");
        }

        try
        {
            await using (var fs = new FileStream(
                             filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920,
                             FileOptions.Asynchronous))
            {
                var buffer = new byte[chunkSize];
                for (var part = 1; part <= totalParts; part++)
                {
                    var read = await ReadChunkAsync(fs, buffer, ct);
                    using var content = new ByteArrayContent(buffer, 0, read);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                    using var partResp = await _http.PutAsync(
                        $"api/v1/uploads/{uploadId}/parts/{part}", content, ct);
                    await EnsureSuccessAsync(partResp, $"upload part {part}/{totalParts}", ct);
                    Console.WriteLine($"  Uploaded {fileInfo.Name}: part {part}/{totalParts} ({read:N0} bytes)");
                }
            }

            using var completeResp = await _http.PostAsJsonAsync(
                $"api/v1/uploads/{uploadId}/complete",
                new { expectedSha256 },
                ct);
            await EnsureSuccessAsync(completeResp, "complete upload", ct);

            var doneJson = await completeResp.Content.ReadFromJsonAsync<JsonElement>(ct);
            return doneJson.GetProperty("sha256").GetString()!;
        }
        catch
        {
            await TryAbortUploadAsync(uploadId);
            throw;
        }
    }

    public async Task<string> PushPackageAsync(string feedSlug, object payload, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync(
            $"api/v1/feeds/{Uri.EscapeDataString(feedSlug)}/push",
            payload,
            ct);
        await EnsureSuccessAsync(resp, "push package", ct);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return JsonSerializer.Serialize(json, JsonOptions);
    }

    public async Task<string> PromotePackageAsync(
        string sourceFeedSlug,
        string targetFeedSlug,
        string packageId,
        string version,
        string? comment,
        string? sourceToken,
        CancellationToken ct)
    {
        var path =
            $"api/v1/feeds/{Uri.EscapeDataString(sourceFeedSlug)}/packages/{Uri.EscapeDataString(packageId)}/versions/{Uri.EscapeDataString(version)}/promote";
        using var req = new HttpRequestMessage(HttpMethod.Post, path);
        // Keep sourceToken strictly in the X-WingKitty-Source-Token header, never in the JSON body.
        req.Content = JsonContent.Create(new { targetFeedSlug, comment });
        if (!string.IsNullOrWhiteSpace(sourceToken))
        {
            var trimmedSource = sourceToken.Trim();
            if (trimmedSource.Any(c => c is '\r' or '\n' or '\0'))
                throw new ArgumentException("Source token contains illegal control characters.", nameof(sourceToken));

            req.Headers.Add("X-WingKitty-Source-Token", trimmedSource);
        }

        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, "promote package", ct);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        return JsonSerializer.Serialize(json, JsonOptions);
    }

    public void Dispose() => _http.Dispose();

    private async Task TryAbortUploadAsync(Guid uploadId)
    {
        try
        {
            using var resp = await _http.DeleteAsync($"api/v1/uploads/{uploadId}", CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Best-effort abort cleanup
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920, FileOptions.Asynchronous);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexStringLower(hash);
    }

    private static async Task<int> ReadChunkAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (n <= 0)
                break;

            total += n;
        }

        return total;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await response.Content.ReadAsStringAsync(ct);
        throw new InvalidOperationException(
            $"WingKitty API {operation} failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {body}");
    }
}
