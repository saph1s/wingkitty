using Microsoft.Extensions.Options;
using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Options;

public sealed class WingKittyOptions
{
    public const string SectionName = "WingKitty";

    public string PublicBaseUrl { get; set; } = "https://localhost:8443";
    public DatabaseOptions Database { get; set; } = new();
    public StorageOptions Storage { get; set; } = new();
    public SecurityOptions Security { get; set; } = new();
    public NetworkOptions Network { get; set; } = new();
    public AuthOptions Auth { get; set; } = new();
    public ObservabilityOptions Observability { get; set; } = new();
    public NotificationsOptions Notifications { get; set; } = new();
    public UpstreamOptions Upstream { get; set; } = new();
    public LinkHealthOptions LinkHealth { get; set; } = new();
}

public sealed class DatabaseOptions
{
    public string ConnectionString { get; set; } = string.Empty;
    public bool AutoMigrate { get; set; } = true;
}

public sealed class StorageOptions
{
    public BlobStorageProvider Provider { get; set; } = BlobStorageProvider.Local;
    public DeliveryMode DeliveryMode { get; set; } = DeliveryMode.Proxied;
    public string LocalPath { get; set; } = "/var/lib/wingkitty/blobs";
    public string? XAccelPrefix { get; set; }
    public string? CdnBaseUrl { get; set; }
    public int SignedUrlTtlMinutes { get; set; } = 15;
    public int UploadSessionTtlHours { get; set; } = 24;
    public long MaxChunkSizeBytes { get; set; } = 128L * 1024 * 1024;
    public long MaxTotalUploadBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public S3StorageOptions S3 { get; set; } = new();
}

public sealed class S3StorageOptions
{
    public string? Endpoint { get; set; }
    public string? PublicEndpoint { get; set; }
    public string Region { get; set; } = "us-east-1";
    public string Bucket { get; set; } = "wingkitty";
    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }
    public bool ForcePathStyle { get; set; } = true;
}

public sealed class SecurityOptions
{
    public string? KekFile { get; set; }
    public string? SecretsDir { get; set; }
    public bool PreferPostQuantumSignatures { get; set; } = true;

    /// <summary>
    /// Optional paths to PEM/DER certificate files or directories containing enterprise Code Signing root CAs
    /// trusted for Authenticode chain validation when a feed has <c>RequireAuthenticode</c> enabled without
    /// pinned leaf thumbprints.
    /// </summary>
    public string[] TrustedAuthenticodeRootPaths { get; set; } = [];

    /// <summary>
    /// Enables online CRL/OCSP revocation checks during Authenticode X.509 chain validation.
    /// Defaults to <see langword="false"/> for air-gapped / offline corporate networks.
    /// </summary>
    public bool CheckAuthenticodeRevocation { get; set; }
}

public sealed class NetworkOptions
{
    public bool AirGap { get; set; }

    /// <summary>
    /// Trusted reverse-proxy CIDR ranges allowed to supply X-Forwarded-For / X-Forwarded-Proto.
    /// Defaults to loopback only; explicitly configure your reverse-proxy/ingress subnet in production
    /// or container bridge deployments.
    /// </summary>
    public string[] KnownProxyNetworks { get; set; } =
    [
        "127.0.0.1/32",
        "::1/128",
    ];
}

public sealed class AuthOptions
{
    public string BootstrapAdminUsername { get; set; } = "admin";
    public string? BootstrapAdminPassword { get; set; }
    public int SessionCookieExpireHours { get; set; } = 12;
    public OidcOptions Oidc { get; set; } = new();
}

public sealed class OidcOptions
{
    public bool Enabled { get; set; }
    public string? Authority { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string GroupsClaim { get; set; } = "groups";
    public string UsernameClaim { get; set; } = "preferred_username";
    public string? AdminGroup { get; set; }
}

public sealed class ObservabilityOptions
{
    public bool EnableOpenApi { get; set; }
    public SentryOptions Sentry { get; set; } = new();
}

public sealed class SentryOptions
{
    public string? Dsn { get; set; }
    public string? Environment { get; set; }
    public double TracesSampleRate { get; set; } = 0.2;
    public bool SendDefaultPii { get; set; }
}

public sealed class NotificationsOptions
{
    public int HttpTimeoutSeconds { get; set; } = 10;
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Allows outbound notification webhooks and SMTP relays to target private RFC1918/loopback addresses.
    /// Defaults to <see langword="false"/> to protect against SSRF (enable explicitly for internal receivers).
    /// </summary>
    public bool AllowPrivateNetworkWebhooks { get; set; }
}

public sealed class UpstreamOptions
{
    public const string DefaultSourceMsixUrl = "https://cdn.winget.microsoft.com/cache/source.msix";

    public const string DefaultManifestRawBaseUrl =
        "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/manifests";

    public const string DefaultManifestApiBaseUrl =
        "https://api.github.com/repos/microsoft/winget-pkgs/contents/manifests";

    public bool Enabled { get; set; } = true;
    public string SourceName { get; set; } = "winget-pkgs";
    public string SourceMsixUrl { get; set; } = DefaultSourceMsixUrl;
    public string ManifestRawBaseUrl { get; set; } = DefaultManifestRawBaseUrl;
    public string ManifestApiBaseUrl { get; set; } = DefaultManifestApiBaseUrl;
    public string? GitHubToken { get; set; }
    public int SyncIntervalHours { get; set; } = 12;
    public int HttpTimeoutSeconds { get; set; } = 60;
    public int MaxRedirects { get; set; } = 5;
    public long MaxSourceMsixBytes { get; set; } = 256L * 1024 * 1024;
    public long MaxIndexDbBytes { get; set; } = 512L * 1024 * 1024;
    public long MaxManifestFileBytes { get; set; } = 512L * 1024;
    public long MaxRehostFileBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// Allows upstream sync and mirror downloads to target private RFC1918/loopback hosts.
    /// Defaults to <see langword="false"/> to protect against SSRF.
    /// </summary>
    public bool AllowPrivateNetworkUrls { get; set; }
}

public sealed class LinkHealthOptions
{
    public bool Enabled { get; set; } = true;
    public int CheckIntervalHours { get; set; } = 6;
    public bool VerifyHash { get; set; } = true;
    public bool AutoQuarantineOnHashDrift { get; set; }
    public long MaxHashCheckBytes { get; set; } = 512L * 1024 * 1024;
    public int BatchSize { get; set; } = 100;
}

public sealed class WingKittyOptionsValidator : IValidateOptions<WingKittyOptions>
{
    public ValidateOptionsResult Validate(string? name, WingKittyOptions options)
    {
        var errors = new List<string>();

        if (options.Upstream.SyncIntervalHours < 1)
            errors.Add("WingKitty:Upstream:SyncIntervalHours must be >= 1.");
        if (options.Upstream.HttpTimeoutSeconds is < 1 or > 600)
            errors.Add("WingKitty:Upstream:HttpTimeoutSeconds must be between 1 and 600.");
        if (options.Upstream.MaxRedirects is < 0 or > 20)
            errors.Add("WingKitty:Upstream:MaxRedirects must be between 0 and 20.");
        if (options.Upstream.MaxSourceMsixBytes <= 0)
            errors.Add("WingKitty:Upstream:MaxSourceMsixBytes must be > 0.");
        if (options.Upstream.MaxIndexDbBytes <= 0)
            errors.Add("WingKitty:Upstream:MaxIndexDbBytes must be > 0.");
        if (options.Upstream.MaxManifestFileBytes <= 0)
            errors.Add("WingKitty:Upstream:MaxManifestFileBytes must be > 0.");
        if (options.Upstream.MaxRehostFileBytes <= 0)
            errors.Add("WingKitty:Upstream:MaxRehostFileBytes must be > 0.");

        ValidateHttpUrl(options.Upstream.SourceMsixUrl, "WingKitty:Upstream:SourceMsixUrl", errors);
        ValidateHttpUrl(options.Upstream.ManifestRawBaseUrl, "WingKitty:Upstream:ManifestRawBaseUrl", errors);
        ValidateHttpUrl(options.Upstream.ManifestApiBaseUrl, "WingKitty:Upstream:ManifestApiBaseUrl", errors);

        if (options.LinkHealth.CheckIntervalHours < 1)
            errors.Add("WingKitty:LinkHealth:CheckIntervalHours must be >= 1.");
        if (options.LinkHealth.MaxHashCheckBytes <= 0)
            errors.Add("WingKitty:LinkHealth:MaxHashCheckBytes must be > 0.");
        if (options.LinkHealth.BatchSize is < 1 or > 200)
            errors.Add("WingKitty:LinkHealth:BatchSize must be between 1 and 200.");

        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }

    private static void ValidateHttpUrl(string value, string key, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add($"{key} must be a valid absolute HTTP(S) URL.");
        }
    }
}
