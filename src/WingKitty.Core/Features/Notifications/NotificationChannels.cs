using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using WingKitty.Core.Notifications;
using WingKitty.Core.Options;

namespace WingKitty.Core.Features.Notifications;

public sealed class NotificationHttpException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal static partial class NotificationChannelHelpers
{
    public const string HttpClientName = "WingKitty.Notifications";

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private static readonly FrozenSet<string> ReservedHeaders = new[]
    {
        "Host",
        "Content-Length",
        "Content-Type",
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Proxy-Authorization",
        "Cookie",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"https?://[^\s'""<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRedactRegex();

    public static Dictionary<string, string> ParseConfig(string configJson)
    {
        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(configJson);
        return parsed is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
    }

    public static string RequireField(Dictionary<string, string> cfg, string key)
    {
        if (cfg.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
            return val.Trim();

        throw new ArgumentException($"Notification channel configuration is missing required field '{key}'.");
    }

    public static string? OptionalField(Dictionary<string, string> cfg, string key) =>
        cfg.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val.Trim() : null;

    public static async Task<Uri> ValidateWebhookUriAsync(
        string rawUrl,
        WingKittyOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Network.AirGap)
        {
            throw new InvalidOperationException(
                "Outbound HTTP notifications are disabled while AirGap mode is enabled.");
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            // Never echo rawUrl into exception text because Slack/Discord webhook URLs embed bearer secrets.
            throw new ArgumentException("Webhook URL must be a valid HTTP or HTTPS absolute URL.");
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
            throw new ArgumentException("Notification target host is required.");

        var addresses = IPAddress.TryParse(host, out var literalIp)
            ? [literalIp]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);

        if (addresses.Length == 0)
        {
            throw new InvalidOperationException(
                $"Notification target host '{host}' did not resolve to any IP address.");
        }

        if (!options.Notifications.AllowPrivateNetworkWebhooks && addresses.Any(IsBlockedNetworkAddress))
        {
            throw new InvalidOperationException(
                $"Notification target host '{host}' resolves to a private, loopback, or reserved network address, which is blocked by SSRF policy.");
        }

        return addresses;
    }

    public static SocketsHttpHandler CreateSsrfProtectedHttpHandler(IOptions<WingKittyOptions> optionsAccessor) =>
        new()
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var opt = optionsAccessor.Value;
                if (opt.Network.AirGap)
                {
                    throw new InvalidOperationException(
                        "Outbound HTTP notifications are disabled while AirGap mode is enabled.");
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

    public static void ValidateCustomHeader(string name, string value)
    {
        if (ReservedHeaders.Contains(name) ||
            name.StartsWith("X-WingKitty-", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Custom header '{name}' is reserved and cannot be overridden.");
        }

        if (name.Any(c => char.IsControl(c) || c is ':' or ' ') ||
            value.Any(c => c is '\r' or '\n' or '\0'))
        {
            throw new ArgumentException("Custom header name or value contains illegal control characters.");
        }
    }

    public static string SanitizeErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return string.Empty;

        var redacted = UrlRedactRegex().Replace(message, "[redacted-url]");
        return redacted.Length > 500 ? redacted[..500] : redacted;
    }

    public static string ComputeHmacSha256Hex(string secret, string payload)
    {
        var key = Encoding.UTF8.GetBytes(secret);
        var data = Encoding.UTF8.GetBytes(payload);
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, data));
    }

    public static async Task PostJsonAsync(
        IHttpClientFactory httpClientFactory,
        Uri uri,
        string jsonPayload,
        Dictionary<string, string>? headers,
        CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

        if (headers is not null)
        {
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response =
            await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            throw new NotificationHttpException(
                (int)response.StatusCode,
                $"HTTP {(int)response.StatusCode} redirect blocked by SSRF policy");
        }

        if (!response.IsSuccessStatusCode)
        {
            // Never echo raw upstream response bodies into persisted delivery logs (prevents SSRF response oracle).
            throw new NotificationHttpException(
                (int)response.StatusCode,
                $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".Trim());
        }
    }

    internal static bool IsBlockedNetworkAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return true;

        return address.AddressFamily == AddressFamily.InterNetwork
            ? IsBlockedIpv4(address.GetAddressBytes())
            : IsBlockedIpv6(address);
    }

    public static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            return value;

        return value[..maxLength];
    }

    private static bool IsBlockedIpv4(byte[] b) =>
        b[0] is 0 or 10 or 127 or >= 224 ||
        (b[0] == 100 && b[1] is >= 64 and <= 127) ||
        (b[0] == 169 && b[1] == 254) ||
        (b[0] == 172 && b[1] is >= 16 and <= 31) ||
        (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2) ||
        (b[0] == 192 && b[1] == 88 && b[2] == 99) ||
        (b[0] == 192 && b[1] == 168) ||
        (b[0] == 198 && b[1] is 18 or 19) ||
        (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
        (b[0] == 203 && b[1] == 0 && b[2] == 113);

    private static bool IsBlockedIpv6(IPAddress address)
    {
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast)
            return true;

        var v6 = address.GetAddressBytes();
        var isAllZeroFirst96 = v6[..12].All(b => b == 0);
        // IPv4-translated IPv6 (RFC 2765): ::ffff:0:0:0/96
        var isIpv4Translated = v6[..8].All(b => b == 0) &&
                               v6[8] == 0xFF && v6[9] == 0xFF &&
                               v6[10] == 0x00 && v6[11] == 0x00;
        // Block deprecated IPv4-compatible IPv6 (::/96), IPv4-translated (::ffff:0:0:0/96),
        // discard-only (100::/64), NAT64 well-known (64:ff9b::/96) & local-use (64:ff9b:1::/48),
        // documentation (2001:db8::/32), 6to4 (2002::/16), Teredo (2001:0000::/32), and multicast (ff00::/8).
        return isAllZeroFirst96 ||
               isIpv4Translated ||
               v6[0] == 0xFF ||
               (v6[0] == 0x01 && v6[1] == 0x00 && v6[2] == 0x00 && v6[3] == 0x00 &&
                v6[4] == 0x00 && v6[5] == 0x00 && v6[6] == 0x00 && v6[7] == 0x00) ||
               (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xFF && v6[3] == 0x9B) ||
               (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0D && v6[3] == 0xB8) ||
               (v6[0] == 0x20 && v6[1] == 0x02) ||
               (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x00 && v6[3] == 0x00);
    }
}

/// <summary>
/// Generic HTTP Webhook channel emitting canonical JSON with optional HMAC-SHA256 signing
/// (<c>X-WingKitty-Signature-256</c>) and custom authentication header.
/// </summary>
public sealed class GenericWebhookChannel(
    IHttpClientFactory httpClientFactory,
    IOptions<WingKittyOptions> options) : INotificationChannel
{
    public string ProviderKey => "webhook";

    public async Task SendAsync(
        string configJson,
        NotificationEvent notification,
        CancellationToken cancellationToken = default)
    {
        var cfg = NotificationChannelHelpers.ParseConfig(configJson);
        var url = NotificationChannelHelpers.RequireField(cfg, "url");
        var uri = await NotificationChannelHelpers.ValidateWebhookUriAsync(url, options.Value, cancellationToken);

        var payload = BuildPayloadJson(notification);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-WingKitty-Event"] = notification.EventType,
        };

        var secret = NotificationChannelHelpers.OptionalField(cfg, "secret");
        if (!string.IsNullOrEmpty(secret))
        {
            headers["X-WingKitty-Signature-256"] =
                $"sha256={NotificationChannelHelpers.ComputeHmacSha256Hex(secret, payload)}";
        }

        var customHeaderName = NotificationChannelHelpers.OptionalField(cfg, "customHeaderName");
        var customHeaderValue = NotificationChannelHelpers.OptionalField(cfg, "customHeaderValue");
        if (!string.IsNullOrEmpty(customHeaderName) && !string.IsNullOrEmpty(customHeaderValue))
        {
            NotificationChannelHelpers.ValidateCustomHeader(customHeaderName, customHeaderValue);
            headers[customHeaderName] = customHeaderValue;
        }

        await NotificationChannelHelpers.PostJsonAsync(httpClientFactory, uri, payload, headers, cancellationToken);
    }

    public static string BuildPayloadJson(NotificationEvent notification) =>
        JsonSerializer.Serialize(new
        {
            eventType = notification.EventType,
            title = notification.Title,
            message = notification.Message,
            occurredAt = notification.OccurredAt,
            metadata = notification.Metadata,
        }, NotificationChannelHelpers.JsonOptions);
}

/// <summary>
/// Discord Webhook channel with rich color-coded embeds.
/// </summary>
public sealed class DiscordNotificationChannel(
    IHttpClientFactory httpClientFactory,
    IOptions<WingKittyOptions> options) : INotificationChannel
{
    public string ProviderKey => "discord";

    public async Task SendAsync(
        string configJson,
        NotificationEvent notification,
        CancellationToken cancellationToken = default)
    {
        var cfg = NotificationChannelHelpers.ParseConfig(configJson);
        var url = NotificationChannelHelpers.RequireField(cfg, "webhookUrl");
        var uri = await NotificationChannelHelpers.ValidateWebhookUriAsync(url, options.Value, cancellationToken);
        var username = NotificationChannelHelpers.OptionalField(cfg, "username") ?? "WingKitty";

        var payload = BuildPayloadJson(notification, username);
        await NotificationChannelHelpers.PostJsonAsync(httpClientFactory, uri, payload, null, cancellationToken);
    }

    public static string BuildPayloadJson(NotificationEvent notification, string username = "WingKitty")
    {
        var color = notification.EventType switch
        {
            NotificationEventTypes.PackageQuarantined or NotificationEventTypes.PackageRejected or
                NotificationEventTypes.PackageHashDrift => 0xDC2626,
            NotificationEventTypes.PackagePendingApproval or NotificationEventTypes.PackageLinkBroken => 0xD97706,
            NotificationEventTypes.PackagePublished or NotificationEventTypes.PackageApproved or
                NotificationEventTypes.PackagePromoted => 0x16A34A,
            _ => 0x2563EB,
        };

        var fields = (notification.Metadata ?? new Dictionary<string, string>())
            .Take(25)
            .Select(kv => new
            {
                name = NotificationChannelHelpers.Truncate(kv.Key, 256),
                value = NotificationChannelHelpers.Truncate(kv.Value, 1024),
                inline = true,
            })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            username,
            embeds = new[]
            {
                new
                {
                    title = NotificationChannelHelpers.Truncate(notification.Title, 256),
                    description = NotificationChannelHelpers.Truncate(notification.Message, 4096),
                    color,
                    timestamp = notification.OccurredAt.ToString("O"),
                    fields,
                    footer = new { text = $"WingKitty · {notification.EventType}" },
                },
            },
        }, NotificationChannelHelpers.JsonOptions);
    }
}

/// <summary>
/// Slack-compatible Incoming Webhook channel supporting custom webhook URLs
/// (works out of the box with Slack, Zulip Slack-compatible incoming webhooks, Mattermost, and Rocket.Chat).
/// </summary>
public sealed class SlackCompatibleChannel(
    IHttpClientFactory httpClientFactory,
    IOptions<WingKittyOptions> options) : INotificationChannel
{
    public string ProviderKey => "slack";

    public async Task SendAsync(
        string configJson,
        NotificationEvent notification,
        CancellationToken cancellationToken = default)
    {
        var cfg = NotificationChannelHelpers.ParseConfig(configJson);
        var url = NotificationChannelHelpers.RequireField(cfg, "webhookUrl");
        var uri = await NotificationChannelHelpers.ValidateWebhookUriAsync(url, options.Value, cancellationToken);

        var channel = NotificationChannelHelpers.OptionalField(cfg, "channel");
        var username = NotificationChannelHelpers.OptionalField(cfg, "username") ?? "WingKitty";
        var payload = BuildPayloadJson(notification, channel, username);

        await NotificationChannelHelpers.PostJsonAsync(httpClientFactory, uri, payload, null, cancellationToken);
    }

    public static string BuildPayloadJson(
        NotificationEvent notification,
        string? channel = null,
        string username = "WingKitty")
    {
        var color = notification.EventType switch
        {
            NotificationEventTypes.PackageQuarantined or NotificationEventTypes.PackageRejected or
                NotificationEventTypes.PackageHashDrift => "#dc2626",
            NotificationEventTypes.PackagePendingApproval or NotificationEventTypes.PackageLinkBroken => "#d97706",
            NotificationEventTypes.PackagePublished or NotificationEventTypes.PackageApproved or
                NotificationEventTypes.PackagePromoted => "#16a34a",
            _ => "#2563eb",
        };

        var fields = (notification.Metadata ?? new Dictionary<string, string>())
            .Select(kv => new { title = kv.Key, value = kv.Value, @short = true })
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            username,
            channel,
            text = $"*{notification.Title}*\n{notification.Message}",
            attachments = new[]
            {
                new
                {
                    color,
                    title = notification.Title,
                    text = notification.Message,
                    fields,
                    footer = $"WingKitty · {notification.EventType}",
                    ts = notification.OccurredAt.ToUnixTimeSeconds(),
                },
            },
        }, NotificationChannelHelpers.JsonOptions);
    }
}

/// <summary>
/// SMTP Email notification channel powered by MailKit (supporting strict STARTTLS, implicit TLS, SSRF host validation, and AUTH).
/// </summary>
public sealed class SmtpNotificationChannel(IOptions<WingKittyOptions> options) : INotificationChannel
{
    public string ProviderKey => "smtp";

    public async Task SendAsync(
        string configJson,
        NotificationEvent notification,
        CancellationToken cancellationToken = default)
    {
        if (options.Value.Network.AirGap)
            throw new InvalidOperationException("SMTP notifications are disabled while AirGap mode is enabled.");

        var cfg = NotificationChannelHelpers.ParseConfig(configJson);
        var host = NotificationChannelHelpers.RequireField(cfg, "host");
        var validatedAddresses = await NotificationChannelHelpers.ResolveAndValidateHostAddressesAsync(
            host, options.Value, cancellationToken);

        var portRaw = NotificationChannelHelpers.OptionalField(cfg, "port") ?? "587";
        if (!int.TryParse(portRaw, out var port) || port is < 1 or > 65535)
            throw new ArgumentException($"Invalid SMTP port '{portRaw}'.");

        var fromAddress = NotificationChannelHelpers.RequireField(cfg, "fromAddress");
        var toAddressesRaw = NotificationChannelHelpers.RequireField(cfg, "toAddresses");
        var recipients = toAddressesRaw
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (recipients.Length == 0)
            throw new ArgumentException("At least one SMTP recipient address is required.");

        var subjectPrefix = NotificationChannelHelpers.OptionalField(cfg, "subjectPrefix") ?? "[WingKitty]";
        var useTls = !string.Equals(
            NotificationChannelHelpers.OptionalField(cfg, "useTls"), "false", StringComparison.OrdinalIgnoreCase);
        var username = NotificationChannelHelpers.OptionalField(cfg, "username");
        var password = NotificationChannelHelpers.OptionalField(cfg, "password");

        using var message = BuildMimeMessage(fromAddress, recipients, subjectPrefix, notification);

        // Fail closed when TLS is enabled: never silently downgrade STARTTLS to plaintext.
        var secureOptions = SecureSocketOptions.None;
        if (useTls)
            secureOptions = port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;

        var timeoutMs = Math.Clamp(options.Value.Notifications.HttpTimeoutSeconds, 2, 60) * 1000;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        // Connect directly to a pre-validated IPAddress to eliminate DNS rebinding (TOCTOU SSRF),
        // while preserving original host for TLS SNI and certificate hostname verification.
        await using var networkStream = await ConnectValidatedStreamAsync(
            validatedAddresses, port, timeoutCts.Token, cancellationToken);

        using var smtp = new SmtpClient();
        smtp.Timeout = timeoutMs;
        await smtp.ConnectAsync(networkStream, host, port, secureOptions, timeoutCts.Token);
        if (!string.IsNullOrEmpty(username))
            await smtp.AuthenticateAsync(username, password ?? string.Empty, timeoutCts.Token);

        await smtp.SendAsync(new SmtpSendRequest(message), timeoutCts.Token);
        await smtp.DisconnectAsync(quit: true, timeoutCts.Token);
    }

    private static async Task<NetworkStream> ConnectValidatedStreamAsync(
        IPAddress[] addresses,
        int port,
        CancellationToken timeoutToken,
        CancellationToken callerToken)
    {
        Exception? lastException = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            try
            {
                await socket.ConnectAsync(address, port, timeoutToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException)
            {
                socket.Dispose();
                if (callerToken.IsCancellationRequested)
                    throw;

                throw new TimeoutException(
                    $"SMTP TCP connection to validated host addresses on port {port} timed out.");
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                lastException = ex;
            }
        }

        throw new IOException(
            $"Unable to establish SMTP TCP connection to validated host addresses on port {port}.",
            lastException);
    }

    private static MimeMessage BuildMimeMessage(
        string fromAddress,
        string[] recipients,
        string subjectPrefix,
        NotificationEvent notification)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(fromAddress));
        foreach (var recipient in recipients)
            message.To.Add(MailboxAddress.Parse(recipient));

        message.Subject = $"{subjectPrefix} {notification.Title}".Trim();

        var bodyBuilder = new StringBuilder();
        bodyBuilder.AppendLine(notification.Message);
        bodyBuilder.AppendLine();
        bodyBuilder.AppendLine(CultureInfo.InvariantCulture, $"Event: {notification.EventType}");
        bodyBuilder.AppendLine(CultureInfo.InvariantCulture, $"Time (UTC): {notification.OccurredAt:O}");
        if (notification.Metadata is { Count: > 0 })
        {
            bodyBuilder.AppendLine();
            foreach (var (k, v) in notification.Metadata)
                bodyBuilder.AppendLine(CultureInfo.InvariantCulture, $"{k}: {v}");
        }

        message.Body = new TextPart("plain") { Text = bodyBuilder.ToString() };
        return message;
    }
}
