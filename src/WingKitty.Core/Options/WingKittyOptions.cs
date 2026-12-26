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
}

public sealed class NetworkOptions
{
    public bool AirGap { get; set; }
}

public sealed class AuthOptions
{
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
}

public sealed class ObservabilityOptions
{
    public SentryOptions Sentry { get; set; } = new();
}

public sealed class SentryOptions
{
    public string? Dsn { get; set; }
    public string? Environment { get; set; }
    public double TracesSampleRate { get; set; } = 0.2;
    public bool SendDefaultPii { get; set; }
}
