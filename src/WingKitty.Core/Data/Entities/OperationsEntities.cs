using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Data.Entities;

public sealed class UpstreamWatcher
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid PackageId { get; set; }
    public UpstreamKind Provider { get; set; } = UpstreamKind.GitHub;
    public required string SourceUrl { get; set; }
    public string? AssetRegex { get; set; }
    public string? EncryptedSecret { get; set; }
    public required string CronExpression { get; set; }
    public bool AutoPublish { get; set; }
    public string? LastSeenVersion { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public bool Enabled { get; set; } = true;

    public Package Package { get; set; } = null!;
}

public sealed class WorkstationProfile
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Slug { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }
    public Guid? DefaultFeedId { get; set; }
    public ProfileOutputFormat OutputFormat { get; set; } = ProfileOutputFormat.WinGetImport;
    public string? ExtraDscResourcesJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Feed? DefaultFeed { get; set; }
    public ICollection<ProfileItem> Items { get; set; } = [];
}

public sealed class ProfileItem
{
    public Guid ProfileId { get; set; }
    public required string PackageIdentifier { get; set; }
    public string? PinnedVersion { get; set; }
    public string? Scope { get; set; }
    public int SortOrder { get; set; }

    public WorkstationProfile Profile { get; set; } = null!;
}

public sealed class AuditEvent
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public long SequenceNumber { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public Guid? ActorUserId { get; set; }
    public string? ActorName { get; set; }
    public required string Action { get; set; }
    public required string ResourceType { get; set; }
    public required string ResourceId { get; set; }
    public string? DetailsJson { get; set; }
    public string? SourceIp { get; set; }
    public string? PreviousHashSha512 { get; set; }
    public string? EntryHashSha512 { get; set; }
}

public sealed class AuditCheckpoint
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid? FromEventId { get; set; }
    public Guid ToEventId { get; set; }
    public int EventCount { get; set; }
    public required string HeadHashSha512 { get; set; }
    public required string SigningKeyId { get; set; }
    public required string Algorithm { get; set; }
    public required string SignatureBase64 { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SigningKey
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string KeyId { get; set; }
    public required string Algorithm { get; set; }
    public SigningKeyStatus Status { get; set; } = SigningKeyStatus.Active;
    public required string PublicKeyPem { get; set; }
    public required string EncryptedPrivateKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RotatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed class Webhook
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }
    public required string Provider { get; set; }
    public required string EncryptedConfigJson { get; set; }
    public string[] SubscribedEvents { get; set; } = [];
    public Guid? FeedId { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Feed? Feed { get; set; }
    public ICollection<WebhookDelivery> Deliveries { get; set; } = [];
}

public sealed class WebhookDelivery
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid WebhookId { get; set; }
    public required string EventType { get; set; }
    public required string PayloadJson { get; set; }
    public int? HttpStatusCode { get; set; }
    public bool Succeeded { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset AttemptedAt { get; set; } = DateTimeOffset.UtcNow;

    public Webhook Webhook { get; set; } = null!;
}

public sealed class UploadSession
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid FeedId { get; set; }
    public Guid? InitiatedByUserId { get; set; }
    public required string FileName { get; set; }
    public required string ContentType { get; set; }
    public long ExpectedSizeBytes { get; set; }
    public BlobStorageProvider StorageProvider { get; set; }
    public string? ProviderUploadId { get; set; }
    public string? TempStorageKey { get; set; }
    public List<UploadPartRecord>? Parts { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class DownloadDailyStat
{
    public DateOnly Day { get; set; }
    public Guid FeedId { get; set; }
    public Guid PackageId { get; set; }
    public required string PackageVersion { get; set; }
    public long DownloadCount { get; set; }
    public long BytesTransferred { get; set; }
}

public sealed class UpstreamCatalogEntry
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string SourceName { get; set; }
    public required string PackageIdentifier { get; set; }
    public required string Name { get; set; }
    public required string Publisher { get; set; }
    public string? Moniker { get; set; }
    public string? LatestVersion { get; set; }
    public string[] Versions { get; set; } = [];
    public string[] Tags { get; set; } = [];
    public string[] Commands { get; set; } = [];
    public required string SearchText { get; set; }
    public DateTimeOffset SyncedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class UpstreamSyncState
{
    public required string SourceName { get; set; }
    public required string SourceUrl { get; set; }
    public string? ETag { get; set; }
    public string? LastModifiedHeader { get; set; }
    public DateTimeOffset? LastAttemptedAt { get; set; }
    public DateTimeOffset? LastSucceededAt { get; set; }
    public int PackageCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public Guid? LockToken { get; set; }
}

public sealed class GitOpsRepository
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid FeedId { get; set; }
    public required string Name { get; set; }
    public UpstreamKind Provider { get; set; } = UpstreamKind.GitHub;
    public required string RepositoryUrl { get; set; }
    public required string Branch { get; set; }
    public required string ManifestsPath { get; set; }
    public required string EncryptedWebhookSecret { get; set; }
    public string? EncryptedAccessToken { get; set; }
    public bool AutoPublish { get; set; }
    public bool Enabled { get; set; } = true;
    public string? LastCommitSha { get; set; }
    public DateTimeOffset? LastSyncedAt { get; set; }
    public string? LastStatus { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Feed Feed { get; set; } = null!;
}
