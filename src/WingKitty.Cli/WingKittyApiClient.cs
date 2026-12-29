using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WingKitty.Cli;

internal sealed record PromotePackageRequest(
    string SourceFeedSlug,
    string TargetFeedSlug,
    string PackageId,
    string Version,
    string? Comment,
    string? SourceToken);

internal sealed class WingKittyApiClient : IDisposable
{
    internal const int DefaultChunkSizeBytes = 8 * 1024 * 1024;
    internal const long MinChunkSizeBytes = 1024L * 1024L;
    internal const int MaxParts = 10_000;
    private const int MaxErrorBodyChars = 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly HttpClient _http;
    private readonly Uri _baseUri;
    private readonly TextWriter _progressWriter;

    public WingKittyApiClient(
        string serverUrl,
        string token,
        HttpMessageHandler? messageHandler = null,
        TextWriter? progressWriter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var trimmedToken = ValidateHeaderToken(token, nameof(token), "Token");
        _baseUri = ParseServerUri(serverUrl);
        _progressWriter = progressWriter ?? Console.Error;

        if (_baseUri.Scheme == Uri.UriSchemeHttp && !_baseUri.IsLoopback)
            _progressWriter.WriteLine("Warning: Transmitting WingKitty credentials over unencrypted HTTP.");

        var cliVersion = typeof(WingKittyApiClient).Assembly
                             .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                         ?? "0.1.0";
        var safeVersion = cliVersion.Split('+', 2)[0];

        // Disable automatic redirects so custom credential headers (e.g. X-WingKitty-Source-Token)
        // are never leaked across HTTP redirects to another origin.
        _http = messageHandler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
            : new HttpClient(messageHandler, disposeHandler: false);
        _http.BaseAddress = _baseUri;
        _http.Timeout = TimeSpan.FromMinutes(10);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", trimmedToken);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"WingKitty-CLI/{safeVersion}");
    }

    internal Uri BaseUri => _baseUri;

    internal static (int ChunkSize, int TotalParts) ComputeChunkPlan(long fileLength, long serverMaxChunkSizeBytes)
    {
        if (fileLength <= 0)
            throw new ArgumentOutOfRangeException(nameof(fileLength), "File length must be greater than zero.");

        var clampedMaxChunk = Math.Clamp(serverMaxChunkSizeBytes, MinChunkSizeBytes, int.MaxValue);
        var minChunkForLimit = (fileLength + MaxParts - 1) / MaxParts;
        var effectiveChunk = Math.Min(clampedMaxChunk, Math.Max(DefaultChunkSizeBytes, minChunkForLimit));
        var totalPartsLong = (fileLength + effectiveChunk - 1) / effectiveChunk;

        if (totalPartsLong > MaxParts)
        {
            throw new InvalidOperationException(
                $"File requires {totalPartsLong} chunks of {effectiveChunk:N0} bytes, exceeding the server limit of {MaxParts} parts.");
        }

        return ((int)effectiveChunk, (int)totalPartsLong);
    }

    public async Task<Guid> ResolveFeedIdAsync(string feedSlug, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"api/v1/feeds/{Uri.EscapeDataString(feedSlug)}", ct);
        if (resp.IsSuccessStatusCode)
        {
            var doc = await ReadJsonResponseAsync(resp, "resolve feed", ct);
            if (doc.ValueKind == JsonValueKind.Object &&
                doc.TryGetProperty("id", out var idProp) &&
                idProp.TryGetGuid(out var feedId))
            {
                return feedId;
            }

            throw new InvalidOperationException(
                $"Unexpected response while resolving feed '{feedSlug}' on {_baseUri}: missing 'id' field.");
        }

        var detail = await FormatErrorDetailAsync(resp, ct);
        throw new InvalidOperationException(
            $"Unable to resolve feed '{feedSlug}' on {_baseUri} (HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {detail}). " +
            "Ensure the feed exists and the token allows lookup, or pass --feed-id.");
    }

    public async Task<string> UploadFileChunkedAsync(Guid feedId, string filePath, CancellationToken ct)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            throw new FileNotFoundException($"File not found: {filePath}", filePath);
        if (fileInfo.Length <= 0)
            throw new InvalidOperationException($"File '{fileInfo.Name}' is empty (0 bytes) and cannot be uploaded.");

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

        var initJson = await ReadJsonResponseAsync(initResp, "init upload", ct);
        var uploadId = initJson.GetProperty("uploadId").GetGuid();
        var serverMaxChunk = initJson.TryGetProperty("maxChunkSizeBytes", out var maxProp) &&
                             maxProp.TryGetInt64(out var parsedMax)
            ? parsedMax
            : DefaultChunkSizeBytes;

        try
        {
            var (chunkSize, totalParts) = ComputeChunkPlan(fileInfo.Length, serverMaxChunk);
            await UploadAllPartsAsync(uploadId, fileInfo, chunkSize, totalParts, ct);

            using var completeResp = await _http.PostAsJsonAsync(
                $"api/v1/uploads/{uploadId}/complete",
                new { expectedSha256 },
                ct);
            await EnsureSuccessAsync(completeResp, "complete upload", ct);

            var doneJson = await ReadJsonResponseAsync(completeResp, "complete upload", ct);
            var sha = doneJson.TryGetProperty("sha256", out var shaProp) ? shaProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(sha))
                throw new InvalidOperationException("Server completed upload without returning a blob SHA-256 hash.");

            return sha;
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
        var json = await ReadJsonResponseAsync(resp, "push package", ct);
        return JsonSerializer.Serialize(json, JsonOptions);
    }

    public async Task<string> PromotePackageAsync(PromotePackageRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path =
            $"api/v1/feeds/{Uri.EscapeDataString(request.SourceFeedSlug)}/packages/{Uri.EscapeDataString(request.PackageId)}/versions/{Uri.EscapeDataString(request.Version)}/promote";
        using var req = new HttpRequestMessage(HttpMethod.Post, path);
        // Keep sourceToken strictly in the X-WingKitty-Source-Token header, never in the JSON body.
        req.Content = JsonContent.Create(new { targetFeedSlug = request.TargetFeedSlug, comment = request.Comment });
        if (!string.IsNullOrWhiteSpace(request.SourceToken))
        {
            var trimmedSource = ValidateHeaderToken(request.SourceToken, nameof(request), "Source token");
            req.Headers.Add("X-WingKitty-Source-Token", trimmedSource);
        }

        using var resp = await _http.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, "promote package", ct);
        var json = await ReadJsonResponseAsync(resp, "promote package", ct);
        return JsonSerializer.Serialize(json, JsonOptions);
    }

    public void Dispose() => _http.Dispose();

    private async Task UploadAllPartsAsync(
        Guid uploadId,
        FileInfo fileInfo,
        int chunkSize,
        int totalParts,
        CancellationToken ct)
    {
        await using var fs = new FileStream(
            fileInfo.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var bufferSize = (int)Math.Min(chunkSize, fileInfo.Length);
        var buffer = new byte[bufferSize];
        for (var part = 1; part <= totalParts; part++)
        {
            var read = await ReadChunkAsync(fs, buffer, ct);
            if (read == 0)
            {
                throw new IOException(
                    $"Unexpected end of file while reading '{fileInfo.Name}' at part {part}/{totalParts}.");
            }

            using var content = new ByteArrayContent(buffer, 0, read);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

            using var partResp = await _http.PutAsync(
                $"api/v1/uploads/{uploadId}/parts/{part}", content, ct);
            await EnsureSuccessAsync(partResp, $"upload part {part}/{totalParts}", ct);
            await _progressWriter.WriteLineAsync(
                $"  Uploaded {fileInfo.Name}: part {part}/{totalParts} ({read:N0} bytes)".AsMemory(),
                ct);
        }
    }

    private async Task TryAbortUploadAsync(Guid uploadId)
    {
        try
        {
            using var abortCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await _http.DeleteAsync($"api/v1/uploads/{uploadId}", abortCts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // Best-effort abort cleanup
        }
    }

    private static Uri ParseServerUri(string serverUrl)
    {
        var raw = serverUrl.Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException(
                $"Server URL '{raw}' must be an absolute HTTP or HTTPS URL (e.g. https://winget.corp.local).",
                nameof(serverUrl));
        }

        if (!string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
        {
            throw new ArgumentException(
                $"Server URL '{raw}' must not contain a query string or fragment.",
                nameof(serverUrl));
        }

        var builder = new UriBuilder(parsed);
        builder.Path = string.Concat(builder.Path.TrimEnd('/'), '/');
        return builder.Uri;
    }

    private static string ValidateHeaderToken(string token, string paramName, string label)
    {
        var trimmed = token.Trim();
        if (trimmed.Any(c => c is '\r' or '\n' or '\0'))
            throw new ArgumentException($"{label} contains illegal control characters.", paramName);

        return trimmed;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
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

    private static async Task<JsonElement> ReadJsonResponseAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new InvalidOperationException(
                $"WingKitty API {operation} returned an empty response body (HTTP {(int)response.StatusCode}).");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                $"WingKitty API {operation} returned non-JSON content (HTTP {(int)response.StatusCode}): {TruncateBody(body)}");
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var detail = await FormatErrorDetailAsync(response, ct);
        throw new InvalidOperationException(
            $"WingKitty API {operation} failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {detail}");
    }

    private static async Task<string> FormatErrorDetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body))
            return response.ReasonPhrase ?? "No response body";

        var formatted = TryFormatApiErrorJson(body);
        return formatted ?? TruncateBody(body);
    }

    private static string? TryFormatApiErrorJson(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var root = doc.RootElement;
            var message = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : null;
            var code = root.TryGetProperty("code", out var codeProp) ? codeProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(message))
                return null;

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(code))
                sb.Append('[').Append(code).Append("] ");
            sb.Append(message);

            AppendValidationErrors(sb, root);
            return sb.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AppendValidationErrors(StringBuilder sb, JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errorsProp) || errorsProp.ValueKind != JsonValueKind.Object)
            return;

        var items = errorsProp.EnumerateObject()
            .Select(p => $"{p.Name}: {p.Value}")
            .ToArray();
        if (items.Length > 0)
            sb.Append(" (").Append(string.Join("; ", items)).Append(')');
    }

    private static string TruncateBody(string body)
    {
        var compact = body.Trim().Replace("\r", " ").Replace("\n", " ");
        return compact.Length <= MaxErrorBodyChars
            ? compact
            : compact[..MaxErrorBodyChars] + "...";
    }
}
