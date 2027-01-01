using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using WingKitty.Core.Data.Entities;
using WingKitty.Core.Security;

namespace WingKitty.Core.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<Feed> Feeds => Set<Feed>();
    public DbSet<VirtualFeedMember> VirtualFeedMembers => Set<VirtualFeedMember>();
    public DbSet<FeedToken> FeedTokens => Set<FeedToken>();
    public DbSet<RetentionPolicy> RetentionPolicies => Set<RetentionPolicy>();

    public DbSet<Package> Packages => Set<Package>();
    public DbSet<PackageVersion> PackageVersions => Set<PackageVersion>();
    public DbSet<Installer> Installers => Set<Installer>();
    public DbSet<Blob> Blobs => Set<Blob>();
    public DbSet<FeedBlob> FeedBlobs => Set<FeedBlob>();
    public DbSet<VersionApproval> VersionApprovals => Set<VersionApproval>();

    public DbSet<User> Users => Set<User>();
    public DbSet<Group> Groups => Set<Group>();
    public DbSet<GroupMember> GroupMembers => Set<GroupMember>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<RoleBinding> RoleBindings => Set<RoleBinding>();

    public DbSet<UpstreamWatcher> UpstreamWatchers => Set<UpstreamWatcher>();
    public DbSet<WorkstationProfile> WorkstationProfiles => Set<WorkstationProfile>();
    public DbSet<ProfileItem> ProfileItems => Set<ProfileItem>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<AuditCheckpoint> AuditCheckpoints => Set<AuditCheckpoint>();
    public DbSet<SigningKey> SigningKeys => Set<SigningKey>();
    public DbSet<Webhook> Webhooks => Set<Webhook>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<UploadSession> UploadSessions => Set<UploadSession>();
    public DbSet<DownloadDailyStat> DownloadDailyStats => Set<DownloadDailyStat>();
    public DbSet<UpstreamCatalogEntry> UpstreamCatalogEntries => Set<UpstreamCatalogEntry>();
    public DbSet<UpstreamSyncState> UpstreamSyncStates => Set<UpstreamSyncState>();
    public DbSet<GitOpsRepository> GitOpsRepositories => Set<GitOpsRepository>();

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.HasPostgresExtension("pg_trgm");
        modelBuilder.HasPostgresExtension("citext");

        ConfigureFeeds(modelBuilder);
        ConfigurePackages(modelBuilder);
        ConfigureIdentityAndRbac(modelBuilder);
        ConfigureOperations(modelBuilder);
        SeedSystemRoles(modelBuilder);
    }

    private static void ConfigureFeeds(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Feed>(entity =>
        {
            entity.ToTable("feeds");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Slug).HasMaxLength(64).IsRequired();
            entity.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1024);
            entity.Property(x => x.FeedType).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.AuthMode).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.DeliveryMode).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.SettingsJson).HasColumnType("jsonb");
            entity.HasIndex(x => x.Slug).IsUnique();
        });

        modelBuilder.Entity<VirtualFeedMember>(entity =>
        {
            entity.ToTable("virtual_feed_members");
            entity.HasKey(x => new { x.VirtualFeedId, x.TargetFeedId });
            entity.HasOne(x => x.VirtualFeed)
                .WithMany(f => f.VirtualMembers)
                .HasForeignKey(x => x.VirtualFeedId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.TargetFeed)
                .WithMany()
                .HasForeignKey(x => x.TargetFeedId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.VirtualFeedId, x.Priority });
        });

        modelBuilder.Entity<FeedToken>(entity =>
        {
            entity.ToTable("feed_tokens");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Name).HasMaxLength(128).IsRequired();
            entity.Property(x => x.TokenHash).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Prefix).HasMaxLength(16).IsRequired();
            entity.HasIndex(x => x.TokenHash).IsUnique();
            entity.HasOne(x => x.Feed)
                .WithMany(f => f.Tokens)
                .HasForeignKey(x => x.FeedId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RetentionPolicy>(entity =>
        {
            entity.ToTable("retention_policies");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.HasOne(x => x.Feed)
                .WithMany(f => f.RetentionPolicies)
                .HasForeignKey(x => x.FeedId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigurePackages(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Package>(entity =>
        {
            entity.ToTable("packages");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.PackageIdentifier).HasColumnType("citext").HasMaxLength(128).IsRequired();
            entity.Property(x => x.DefaultName).HasMaxLength(256).IsRequired();
            entity.Property(x => x.DefaultPublisher).HasMaxLength(256).IsRequired();
            entity.Property(x => x.IconBlobSha256).HasMaxLength(64);
            entity.Property(x => x.UpstreamKind).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.UpstreamRef).HasMaxLength(512);
            entity.Property(x => x.CorporateOverlayJson).HasColumnType("jsonb");
            entity.HasIndex(x => new { x.FeedId, x.PackageIdentifier }).IsUnique();
            entity.HasOne(x => x.Feed)
                .WithMany(f => f.Packages)
                .HasForeignKey(x => x.FeedId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PackageVersion>(entity =>
        {
            entity.ToTable("package_versions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Version).HasMaxLength(128).IsRequired();
            entity.Property(x => x.NormalizedVersion).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Channel).HasMaxLength(32);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.QuarantineReason).HasMaxLength(1024);
            entity.Property(x => x.DefaultLocale).HasMaxLength(20).IsRequired();
            entity.Property(x => x.ManifestJson).HasColumnType("jsonb").IsRequired();
            entity.Property<uint>("xmin").IsRowVersion();
            entity.HasIndex(x => new { x.PackageId, x.Version }).IsUnique();
            entity.HasIndex(x => new { x.PackageId, x.Status, x.NormalizedVersion });
            entity.HasIndex(x => new { x.Status, x.CreatedAt });
            entity.HasIndex(x => x.SearchText)
                .HasMethod("gin")
                .HasOperators("gin_trgm_ops");
            entity.HasIndex(x => x.Tags).HasMethod("gin");
            entity.HasIndex(x => x.Monikers).HasMethod("gin");
            entity.HasIndex(x => x.Commands).HasMethod("gin");
            entity.HasOne(x => x.Package)
                .WithMany(p => p.Versions)
                .HasForeignKey(x => x.PackageId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Blob>(entity =>
        {
            entity.ToTable("blobs");
            entity.HasKey(x => x.Sha256);
            entity.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Sha512).HasMaxLength(128).IsRequired();
            entity.Property(x => x.StorageProvider).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.StorageKey).HasMaxLength(512).IsRequired();
            entity.Property(x => x.OriginalFileName).HasMaxLength(512).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(256).IsRequired();
            entity.HasIndex(x => x.Sha512);
        });

        modelBuilder.Entity<FeedBlob>(entity =>
        {
            entity.ToTable("feed_blobs");
            entity.HasKey(x => new { x.FeedId, x.BlobSha256 });
            entity.Property(x => x.BlobSha256).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => x.BlobSha256);
            entity.HasOne(x => x.Feed)
                .WithMany()
                .HasForeignKey(x => x.FeedId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.Blob)
                .WithMany(b => b.FeedAssociations)
                .HasForeignKey(x => x.BlobSha256)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Installer>(entity =>
        {
            entity.ToTable("installers");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.InstallerIdentifier).HasMaxLength(128);
            entity.Property(x => x.Architecture).HasMaxLength(32).IsRequired();
            entity.Property(x => x.InstallerType).HasMaxLength(32).IsRequired();
            entity.Property(x => x.NestedInstallerType).HasMaxLength(32);
            entity.Property(x => x.Scope).HasMaxLength(32);
            entity.Property(x => x.InstallerLocale).HasMaxLength(20);
            entity.Property(x => x.ExternalUrl).HasMaxLength(2048);
            entity.Property(x => x.BlobSha256).HasMaxLength(64);
            entity.Property(x => x.InstallerSha256).HasMaxLength(64).IsRequired();
            entity.Property(x => x.SignatureSha256).HasMaxLength(64);
            entity.Property(x => x.ProductCode).HasMaxLength(255);
            entity.Property(x => x.UpgradeCode).HasMaxLength(255);
            entity.Property(x => x.PackageFamilyName).HasMaxLength(255);
            entity.ComplexCollection(x => x.ArpEntries, json => json.ToJson("ArpEntriesJson"));
            entity.ComplexCollection(x => x.ExpectedReturnCodes, json => json.ToJson("ExpectedReturnCodesJson"));
            entity.ComplexProperty(x => x.Switches, json => json.ToJson("SwitchesJson"));
            entity.Property(x => x.DependenciesJson).HasColumnType("jsonb");
            entity.ComplexProperty(x => x.Authenticode, json => json.ToJson("AuthenticodeJson"));
            entity.Property(x => x.ScanStatus).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.LinkHealthStatus).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(x => x.ProductCode);
            entity.HasIndex(x => x.UpgradeCode);
            entity.HasIndex(x => x.PackageFamilyName);
            entity.HasIndex(x => x.LastCheckedAt)
                .HasFilter("\"BlobSha256\" IS NULL AND \"ExternalUrl\" IS NOT NULL");
            entity.HasOne(x => x.PackageVersion)
                .WithMany(v => v.Installers)
                .HasForeignKey(x => x.PackageVersionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.Blob)
                .WithMany(b => b.Installers)
                .HasForeignKey(x => x.BlobSha256)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<VersionApproval>(entity =>
        {
            entity.ToTable("version_approvals");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Decision).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Comment).HasMaxLength(2000);
            entity.HasOne(x => x.PackageVersion)
                .WithMany(v => v.Approvals)
                .HasForeignKey(x => x.PackageVersionId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureIdentityAndRbac(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("users");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Username).HasColumnType("citext").HasMaxLength(128).IsRequired();
            entity.Property(x => x.Email).HasMaxLength(256);
            entity.Property(x => x.DisplayName).HasMaxLength(256);
            entity.Property(x => x.ExternalId).HasMaxLength(256);
            entity.Property(x => x.IdentitySource).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.PasswordHash).HasMaxLength(512);
            entity.HasIndex(x => x.Username).IsUnique();
            entity.HasIndex(x => new { x.IdentitySource, x.ExternalId })
                .IsUnique()
                .HasFilter("\"ExternalId\" IS NOT NULL");
        });

        modelBuilder.Entity<Group>(entity =>
        {
            entity.ToTable("groups");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Name).HasColumnType("citext").HasMaxLength(128).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(512);
            entity.Property(x => x.ExternalId).HasMaxLength(256);
            entity.Property(x => x.IdentitySource).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(x => x.Name).IsUnique();
            entity.HasIndex(x => new { x.IdentitySource, x.ExternalId })
                .IsUnique()
                .HasFilter("\"ExternalId\" IS NOT NULL");
        });

        modelBuilder.Entity<GroupMember>(entity =>
        {
            entity.ToTable("group_members");
            entity.HasKey(x => new { x.GroupId, x.UserId });
            entity.Property(x => x.MembershipSource).HasConversion<string>().HasMaxLength(32);
            entity.HasOne(x => x.Group)
                .WithMany(g => g.Members)
                .HasForeignKey(x => x.GroupId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.User)
                .WithMany(u => u.GroupMemberships)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Role>(entity =>
        {
            entity.ToTable("roles");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Name).HasColumnType("citext").HasMaxLength(128).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(512);
            entity.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<RoleBinding>(entity =>
        {
            entity.ToTable("role_bindings", table =>
            {
                table.HasCheckConstraint(
                    "ck_role_bindings_subject_xor",
                    "(\"UserId\" IS NOT NULL AND \"GroupId\" IS NULL) OR (\"UserId\" IS NULL AND \"GroupId\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "ck_role_bindings_scope_consistency",
                    "(\"ScopeType\" = 'Global' AND \"FeedId\" IS NULL AND \"PackagePrefix\" IS NULL) OR " +
                    "(\"ScopeType\" = 'Feed' AND \"FeedId\" IS NOT NULL AND \"PackagePrefix\" IS NULL) OR " +
                    "(\"ScopeType\" = 'PackagePrefix' AND \"FeedId\" IS NOT NULL AND \"PackagePrefix\" IS NOT NULL AND btrim(\"PackagePrefix\") <> '')");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.ScopeType).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.PackagePrefix).HasMaxLength(128);
            entity.HasOne(x => x.Role)
                .WithMany(r => r.Bindings)
                .HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.User)
                .WithMany(u => u.RoleBindings)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.Group)
                .WithMany(g => g.RoleBindings)
                .HasForeignKey(x => x.GroupId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.Feed)
                .WithMany()
                .HasForeignKey(x => x.FeedId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.UserId, x.ScopeType, x.FeedId });
            entity.HasIndex(x => new { x.GroupId, x.ScopeType, x.FeedId });
        });
    }

    private static void ConfigureOperations(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UpstreamWatcher>(entity =>
        {
            entity.ToTable("upstream_watchers");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Provider).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.SourceUrl).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.AssetRegex).HasMaxLength(512);
            entity.Property(x => x.CronExpression).HasMaxLength(128).IsRequired();
            entity.Property(x => x.LastSeenVersion).HasMaxLength(128);
            entity.HasOne(x => x.Package)
                .WithOne(p => p.Watcher)
                .HasForeignKey<UpstreamWatcher>(x => x.PackageId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkstationProfile>(entity =>
        {
            entity.ToTable("workstation_profiles");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Slug).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Name).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1024);
            entity.Property(x => x.OutputFormat).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.ExtraDscResourcesJson).HasColumnType("jsonb");
            entity.HasIndex(x => x.Slug).IsUnique();
            entity.HasOne(x => x.DefaultFeed)
                .WithMany()
                .HasForeignKey(x => x.DefaultFeedId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ProfileItem>(entity =>
        {
            entity.ToTable("profile_items");
            entity.HasKey(x => new { x.ProfileId, x.PackageIdentifier });
            entity.Property(x => x.PackageIdentifier).HasColumnType("citext").HasMaxLength(128).IsRequired();
            entity.Property(x => x.PinnedVersion).HasMaxLength(128);
            entity.Property(x => x.Scope).HasMaxLength(32);
            entity.HasOne(x => x.Profile)
                .WithMany(p => p.Items)
                .HasForeignKey(x => x.ProfileId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuditEvent>(entity =>
        {
            entity.ToTable("audit_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.ActorName).HasMaxLength(256);
            entity.Property(x => x.Action).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ResourceType).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ResourceId).HasMaxLength(256).IsRequired();
            entity.Property(x => x.DetailsJson).HasColumnType("jsonb");
            entity.Property(x => x.SourceIp).HasMaxLength(64);
            entity.Property(x => x.PreviousHashSha512).HasMaxLength(128);
            entity.Property(x => x.EntryHashSha512).HasMaxLength(128);
            entity.HasIndex(x => x.SequenceNumber).IsUnique();
            entity.HasIndex(x => x.Timestamp);
            entity.HasIndex(x => new { x.Action, x.SequenceNumber });
            entity.HasIndex(x => new { x.ResourceType, x.ResourceId });
        });

        modelBuilder.Entity<AuditCheckpoint>(entity =>
        {
            entity.ToTable("audit_checkpoints");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.HeadHashSha512).HasMaxLength(128).IsRequired();
            entity.Property(x => x.SigningKeyId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Algorithm).HasMaxLength(64).IsRequired();
            entity.Property(x => x.SignatureBase64).IsRequired();
            entity.HasIndex(x => x.ToEventId).IsUnique();
            entity.HasIndex(x => x.CreatedAt);
            entity.HasIndex(x => x.SigningKeyId);
        });

        modelBuilder.Entity<SigningKey>(entity =>
        {
            entity.ToTable("signing_keys");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.KeyId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Algorithm).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(x => x.KeyId).IsUnique();
            entity.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<Webhook>(entity =>
        {
            entity.ToTable("webhooks");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Name).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Provider).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.Enabled, x.FeedId });
            entity.HasOne(x => x.Feed)
                .WithMany()
                .HasForeignKey(x => x.FeedId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WebhookDelivery>(entity =>
        {
            entity.ToTable("webhook_deliveries");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.EventType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.ErrorMessage).HasMaxLength(2048);
            entity.HasIndex(x => x.AttemptedAt);
            entity.HasIndex(x => new { x.WebhookId, x.AttemptedAt });
            entity.HasOne(x => x.Webhook)
                .WithMany(w => w.Deliveries)
                .HasForeignKey(x => x.WebhookId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UploadSession>(entity =>
        {
            entity.ToTable("upload_sessions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.FileName).HasMaxLength(512).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(256).IsRequired();
            entity.Property(x => x.StorageProvider).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.ProviderUploadId).HasMaxLength(256);
            entity.Property(x => x.TempStorageKey).HasMaxLength(512);
            entity.ComplexCollection(x => x.Parts, json => json.ToJson("PartsJson"));
            entity.HasIndex(x => x.ExpiresAt);
        });

        modelBuilder.Entity<DownloadDailyStat>(entity =>
        {
            entity.ToTable("download_daily_stats");
            entity.HasKey(x => new { x.Day, x.FeedId, x.PackageId, x.PackageVersion });
            entity.Property(x => x.PackageVersion).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => new { x.FeedId, x.Day });
        });

        modelBuilder.Entity<UpstreamCatalogEntry>(entity =>
        {
            entity.ToTable("upstream_catalog_entries");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.SourceName).HasMaxLength(64).IsRequired();
            entity.Property(x => x.PackageIdentifier).HasColumnType("citext").HasMaxLength(128).IsRequired();
            entity.Property(x => x.Name).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Publisher).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Moniker).HasMaxLength(128);
            entity.Property(x => x.LatestVersion).HasMaxLength(128);
            entity.Property(x => x.SearchText).IsRequired();
            entity.HasIndex(x => new { x.SourceName, x.PackageIdentifier }).IsUnique();
            entity.HasIndex(x => x.SearchText)
                .HasMethod("gin")
                .HasOperators("gin_trgm_ops");
            entity.HasIndex(x => x.Tags).HasMethod("gin");
            entity.HasIndex(x => x.Commands).HasMethod("gin");
        });

        modelBuilder.Entity<UpstreamSyncState>(entity =>
        {
            entity.ToTable("upstream_sync_states");
            entity.HasKey(x => x.SourceName);
            entity.Property(x => x.SourceName).HasMaxLength(64).IsRequired();
            entity.Property(x => x.SourceUrl).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.ETag).HasMaxLength(256);
            entity.Property(x => x.LastModifiedHeader).HasMaxLength(128);
            entity.Property(x => x.LastError).HasMaxLength(2048);
        });

        modelBuilder.Entity<GitOpsRepository>(entity =>
        {
            entity.ToTable("gitops_repositories");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasDefaultValueSql("uuidv7()");
            entity.Property(x => x.Name).HasColumnType("citext").HasMaxLength(128).IsRequired();
            entity.Property(x => x.Provider).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.RepositoryUrl).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.Branch).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ManifestsPath).HasMaxLength(512).IsRequired();
            entity.Property(x => x.LastCommitSha).HasMaxLength(128);
            entity.Property(x => x.LastStatus).HasMaxLength(1024);
            entity.HasIndex(x => new { x.FeedId, x.Name }).IsUnique();
            entity.HasOne(x => x.Feed)
                .WithMany()
                .HasForeignKey(x => x.FeedId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DataProtectionKey>(entity => { entity.ToTable("data_protection_keys"); });
    }

    private static void SeedSystemRoles(ModelBuilder modelBuilder)
    {
        var seedTimestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var roles = SystemRoles.All.Select(r => new Role
        {
            Id = r.Id,
            Name = r.Name,
            Description = r.Description,
            IsSystem = true,
            Permissions = r.Permissions,
            CreatedAt = seedTimestamp,
            UpdatedAt = seedTimestamp,
        });

        modelBuilder.Entity<Role>().HasData(roles);
    }
}
