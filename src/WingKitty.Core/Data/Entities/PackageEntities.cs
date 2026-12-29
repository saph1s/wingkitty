using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Data.Entities;

public sealed class Package
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid FeedId { get; set; }
    public required string PackageIdentifier { get; set; }
    public required string DefaultName { get; set; }
    public required string DefaultPublisher { get; set; }
    public string? IconBlobSha256 { get; set; }
    public UpstreamKind UpstreamKind { get; set; } = UpstreamKind.Manual;
    public string? UpstreamRef { get; set; }
    public string? CorporateOverlayJson { get; set; }
    public string[] AllowedGroupIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Feed Feed { get; set; } = null!;
    public ICollection<PackageVersion> Versions { get; set; } = [];
    public UpstreamWatcher? Watcher { get; set; }
}

public sealed class PackageVersion
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid PackageId { get; set; }
    public required string Version { get; set; }
    public required string NormalizedVersion { get; set; }
    public string? Channel { get; set; }
    public PackageVersionStatus Status { get; set; } = PackageVersionStatus.Draft;
    public string? QuarantineReason { get; set; }
    public required string DefaultLocale { get; set; }

    /// <summary>
    /// Canonical WinGet v1.12 manifest JSON payload stored as PostgreSQL jsonb.
    /// </summary>
    public required string ManifestJson { get; set; }

    /// <summary>
    /// Denormalized search text indexed with PostgreSQL pg_trgm GIN.
    /// </summary>
    public required string SearchText { get; set; }

    public string[] Tags { get; set; } = [];
    public string[] Monikers { get; set; } = [];
    public string[] Commands { get; set; } = [];
    public bool IsPinned { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? PublishedAt { get; set; }

    public Package Package { get; set; } = null!;
    public ICollection<Installer> Installers { get; set; } = [];
    public ICollection<VersionApproval> Approvals { get; set; } = [];
}

public sealed class Installer
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid PackageVersionId { get; set; }
    public string? InstallerIdentifier { get; set; }
    public required string Architecture { get; set; }
    public required string InstallerType { get; set; }
    public string? NestedInstallerType { get; set; }
    public string? Scope { get; set; }
    public string? InstallerLocale { get; set; }
    public string? ExternalUrl { get; set; }
    public string? BlobSha256 { get; set; }
    public required string InstallerSha256 { get; set; }
    public string? SignatureSha256 { get; set; }
    public string? ProductCode { get; set; }
    public string? UpgradeCode { get; set; }
    public string? PackageFamilyName { get; set; }
    public List<InstallerArpEntryRecord>? ArpEntries { get; set; }
    public List<InstallerExpectedReturnCodeRecord>? ExpectedReturnCodes { get; set; }
    public InstallerSwitchesRecord? Switches { get; set; }
    public string? DependenciesJson { get; set; }
    public InstallerAuthenticodeRecord? Authenticode { get; set; }
    public ScanStatus ScanStatus { get; set; } = ScanStatus.Pending;
    public LinkHealthStatus LinkHealthStatus { get; set; } = LinkHealthStatus.Unknown;
    public DateTimeOffset? LastCheckedAt { get; set; }

    public PackageVersion PackageVersion { get; set; } = null!;
    public Blob? Blob { get; set; }
}

public sealed class Blob
{
    /// <summary>
    /// Content-addressable primary key (lowercase 64-char hex SHA-256).
    /// </summary>
    public required string Sha256 { get; set; }

    /// <summary>
    /// Secondary SHA-512 hex digest (128 chars) for SBOM, air-gap bundles, and extended integrity checks.
    /// </summary>
    public required string Sha512 { get; set; }

    public BlobStorageProvider StorageProvider { get; set; } = BlobStorageProvider.S3;
    public required string StorageKey { get; set; }
    public long SizeBytes { get; set; }
    public required string OriginalFileName { get; set; }
    public required string ContentType { get; set; }
    public int RefCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<Installer> Installers { get; set; } = [];
    public ICollection<FeedBlob> FeedAssociations { get; set; } = [];
}

/// <summary>
/// Tracks which feeds are authorized to reference a deduplicated CAS <see cref="Blob"/>
/// (recorded on upload completion, MSI repackaging, icon extraction, and cross-feed promotion)
/// to prevent cross-feed CAS IDOR exfiltration by guessing SHA-256 digests.
/// </summary>
public sealed class FeedBlob
{
    public Guid FeedId { get; set; }
    public required string BlobSha256 { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Feed Feed { get; set; } = null!;
    public Blob Blob { get; set; } = null!;
}

public sealed class VersionApproval
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid PackageVersionId { get; set; }
    public Guid ReviewerUserId { get; set; }
    public ApprovalDecision Decision { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public PackageVersion PackageVersion { get; set; } = null!;
}
