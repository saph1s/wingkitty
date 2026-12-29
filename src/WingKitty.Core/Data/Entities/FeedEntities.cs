using WingKitty.Core.Data.Enums;

namespace WingKitty.Core.Data.Entities;

public sealed class Feed
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Slug { get; set; }
    public required string DisplayName { get; set; }
    public string? Description { get; set; }
    public FeedType FeedType { get; set; } = FeedType.Hosted;
    public FeedAuthMode AuthMode { get; set; } = FeedAuthMode.UrlToken;
    public DeliveryMode DeliveryMode { get; set; } = DeliveryMode.Inherit;
    public bool AllowAnonymousCatalog { get; set; }
    public bool RequireAuthenticode { get; set; }
    public bool RequireFourEyesApproval { get; set; }
    public bool IsImmutable { get; set; }
    public bool MirrorRehostBinaries { get; set; } = true;
    public string[] AllowedCidrs { get; set; } = [];
    public string[] AllowedAuthenticodeThumbprints { get; set; } = [];
    public string? SettingsJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<Package> Packages { get; set; } = [];
    public ICollection<VirtualFeedMember> VirtualMembers { get; set; } = [];
    public ICollection<FeedToken> Tokens { get; set; } = [];
    public ICollection<RetentionPolicy> RetentionPolicies { get; set; } = [];
}

public sealed class VirtualFeedMember
{
    public Guid VirtualFeedId { get; set; }
    public Guid TargetFeedId { get; set; }
    public int Priority { get; set; }

    public Feed VirtualFeed { get; set; } = null!;
    public Feed TargetFeed { get; set; } = null!;
}

public sealed class FeedToken
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid FeedId { get; set; }
    public required string Name { get; set; }

    /// <summary>
    /// SHA-512 hex digest of the raw 256-bit CSPRNG token. Raw tokens are never stored.
    /// </summary>
    public required string TokenHash { get; set; }

    public required string Prefix { get; set; }
    public string[] Scopes { get; set; } = ["feed:read"];
    public DateTimeOffset? GraceUntil { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? CreatedByUserId { get; set; }

    public Feed Feed { get; set; } = null!;
}

public sealed class RetentionPolicy
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid FeedId { get; set; }
    public int? KeepLastVersions { get; set; }
    public int? MaxAgeDays { get; set; }
    public bool ProtectPinned { get; set; } = true;
    public bool ProtectPublished { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Feed Feed { get; set; } = null!;
}
