using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.Upstream;

public sealed class AirGapDisabledException(string message) : InvalidOperationException(message);

/// <summary>
/// Represents an upstream HTTP, transport, or SSRF-policy failure that should map to 502/503
/// rather than 409 Conflict on Management API routes.
/// </summary>
public sealed class UpstreamRequestException(string message, int statusCode = 502, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
    public int StatusCode { get; } = statusCode;
}

public sealed record DownloadedFileResult(
    string Sha256,
    string Sha512,
    long SizeBytes,
    string? ContentType);

/// <summary>
/// Provides SSRF-protected HTTP plumbing for upstream mirroring (<c>winget-pkgs</c>,
/// GitHub/GitLab APIs, release watchers, link health, and GitOps). Every hop — including
/// redirects — enforces <c>WingKitty:Network:AirGap</c>, HTTP(S) scheme restriction, IP allowlisting,
/// TLS downgrade prevention, and cross-origin auth-header stripping.
/// </summary>
public static class UpstreamHttpClientFactory
{
    public const string HttpClientName = "WingKitty.Upstream";

    public static void EnsureOutboundAllowed(WingKittyOptions options)
    {
        if (options.Network.AirGap)
        {
            throw new AirGapDisabledException(
                "Upstream network operations are disabled while AirGap mode is enabled.");
        }

        if (!options.Upstream.Enabled)
            throw new InvalidOperationException("Upstream mirroring is disabled by server configuration.");
    }

    public static bool IsSameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    public static string SanitizeUrlForError(Uri uri) =>
        uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}"
            : $"{uri.Scheme}:[redacted]";

    public static string SanitizeUrlForError(string rawUrl) =>
        Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ? SanitizeUrlForError(uri) : "[invalid-url]";

    public static async Task<Uri> ValidateOutboundUriAsync(
        string rawUrl,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Network.AirGap)
        {
            throw new AirGapDisabledException(
                "Upstream network operations are disabled while AirGap mode is enabled.");
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException(
                $"Upstream URL must be an absolute HTTP or HTTPS URL: '{SanitizeUrlForError(rawUrl)}'.");
        }

        await ResolveAndValidateHostAddressesAsync(uri.Host, options, cancellationToken);
        return uri;
    }

    public static async Task<IPAddress[]> ResolveAndValidateHostAddressesAsync(
        string host,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Upstream target host is required.");

        var addresses = IPAddress.TryParse(host, out var literalIp)
            ? [literalIp]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);

        if (addresses.Length == 0)
            throw new InvalidOperationException($"Upstream host '{host}' did not resolve to any IP address.");

        if (!options.Upstream.AllowPrivateNetworkUrls &&
            addresses.Any(NotificationChannelHelpers.IsBlockedNetworkAddress))
        {
            throw new InvalidOperationException(
                $"Upstream host '{host}' resolves to a private, loopback, or reserved network address, which is blocked by SSRF policy.");
        }

        return addresses;
    }

    public static SocketsHttpHandler CreateSsrfProtectedHttpHandler(IOptions<WingKittyOptions> optionsAccessor) =>
        new()
        {
            // Redirects are followed manually in SendWithSafeRedirectsAsync so every hop is re-validated.
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            // Disabled so SHA-256 verification and bounded streaming always inspect exact wire bytes.
            AutomaticDecompression = DecompressionMethods.None,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var opt = optionsAccessor.Value;
                if (opt.Network.AirGap)
                {
                    throw new AirGapDisabledException(
                        "Upstream network operations are disabled while AirGap mode is enabled.");
                }

                var addresses = await ResolveAndValidateHostAddressesAsync(
                    context.DnsEndPoint.Host, opt, cancellationToken);

                Exception? lastError = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true,
                    };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                    {
                        socket.Dispose();
                        lastError = ex;
                        if (cancellationToken.IsCancellationRequested)
                            throw;
                    }
                }

                throw lastError ?? new SocketException((int)SocketError.HostUnreachable);
            },
        };

    public static async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        WingKittyOptions options,
        Action<HttpRequestMessage>? configureRequest,
        CancellationToken cancellationToken)
    {
        var (response, _) = await SendMethodWithSafeRedirectsAsync(
            client, HttpMethod.Get, initialUri, options, configureRequest, cancellationToken);
        return response;
    }

    public static async Task<(HttpResponseMessage Response, Uri FinalUri)> SendMethodWithSafeRedirectsAsync(
        HttpClient client,
        HttpMethod method,
        Uri initialUri,
        WingKittyOptions options,
        Action<HttpRequestMessage>? configureRequest,
        CancellationToken cancellationToken)
    {
        var currentUri = await ValidateOutboundUriAsync(initialUri.AbsoluteUri, options, cancellationToken);
        var currentMethod = method;
        var maxRedirects = Math.Clamp(options.Upstream.MaxRedirects, 0, 10);

        for (var hop = 0; hop <= maxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(currentMethod, currentUri);
            configureRequest?.Invoke(request);

            // Clear request body when a redirect downgraded the method to GET (e.g., 301/302/303).
            if (currentMethod == HttpMethod.Get && method != HttpMethod.Get)
                request.Content = null;

            // Never leak credentials across origin boundaries (scheme, host, or port).
            if (!IsSameOrigin(currentUri, initialUri))
            {
                request.Headers.Authorization = null;
                request.Headers.Remove("PRIVATE-TOKEN");
                request.Headers.Remove("X-Api-Key");
                request.Headers.Remove("X-Gitlab-Token");
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!IsRedirectStatus(response.StatusCode))
                return (response, currentUri);

            var location = response.Headers.Location;
            var statusCode = response.StatusCode;
            response.Dispose();

            if (location is null)
                throw new InvalidOperationException($"Upstream returned HTTP {(int)statusCode} without a Location header.");

            if (hop == maxRedirects)
            {
                throw new InvalidOperationException(
                    $"Upstream exceeded maximum allowed redirect hops ({maxRedirects}).");
            }

            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (currentUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                nextUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Upstream HTTPS-to-HTTP downgrade redirect is blocked by security policy.");
            }

            if (statusCode == HttpStatusCode.SeeOther ||
                (currentMethod != HttpMethod.Head &&
                 currentMethod != HttpMethod.Get &&
                 statusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found))
            {
                currentMethod = HttpMethod.Get;
            }

            currentUri = await ValidateOutboundUriAsync(nextUri.AbsoluteUri, options, cancellationToken);
        }

        throw new InvalidOperationException("Upstream redirect handling terminated unexpectedly.");
    }

    public static async Task<DownloadedFileResult> DownloadToFileBoundedAsync(
        HttpResponseMessage response,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            throw new InvalidOperationException(
                $"Upstream file size ({contentLength} bytes) exceeds maximum allowed limit of {maxBytes} bytes.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var buffer = new byte[81_920];
        long totalBytes = 0;

        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
                break;

            totalBytes += read;
            if (totalBytes > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Upstream file exceeded maximum allowed size of {maxBytes} bytes during download.");
            }

            sha256.AppendData(buffer.AsSpan(0, read));
            sha512.AppendData(buffer.AsSpan(0, read));
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return new DownloadedFileResult(
            Convert.ToHexStringLower(sha256.GetHashAndReset()),
            Convert.ToHexStringLower(sha512.GetHashAndReset()),
            totalBytes,
            response.Content.Headers.ContentType?.MediaType);
    }

    public static async Task<string> ReadTextBoundedAsync(
        HttpResponseMessage response,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            throw new InvalidOperationException(
                $"Upstream text payload ({contentLength} bytes) exceeds maximum allowed limit of {maxBytes} bytes.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[16_384];
        long totalBytes = 0;

        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
                break;

            totalBytes += read;
            if (totalBytes > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Upstream text payload exceeded maximum allowed limit of {maxBytes} bytes.");
            }

            ms.Write(buffer, 0, read);
        }

        var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];

        return System.Text.Encoding.UTF8.GetString(span);
    }

    public static string CreatePrivateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(path);
        }

        return path;
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }

    public static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
}
