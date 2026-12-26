using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace WingKitty.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20261226014718_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,");

        migrationBuilder.CreateTable(
            name: "audit_events",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                Timestamp = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                ActorName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Action = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                ResourceType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ResourceId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                DetailsJson = table.Column<string>(type: "jsonb", nullable: true),
                SourceIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                PreviousHashSha512 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                EntryHashSha512 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_audit_events", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "blobs",
            columns: table => new
            {
                Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Sha512 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                StorageProvider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                StorageKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                OriginalFileName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                ContentType = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                RefCount = table.Column<int>(type: "integer", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_blobs", x => x.Sha256);
            });

        migrationBuilder.CreateTable(
            name: "data_protection_keys",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                FriendlyName = table.Column<string>(type: "text", nullable: true),
                Xml = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_data_protection_keys", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "download_daily_stats",
            columns: table => new
            {
                Day = table.Column<DateOnly>(type: "date", nullable: false),
                FeedId = table.Column<Guid>(type: "uuid", nullable: false),
                PackageId = table.Column<Guid>(type: "uuid", nullable: false),
                PackageVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                DownloadCount = table.Column<long>(type: "bigint", nullable: false),
                BytesTransferred = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_download_daily_stats", x => new { x.Day, x.FeedId, x.PackageId, x.PackageVersion });
            });

        migrationBuilder.CreateTable(
            name: "feeds",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                Slug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Description = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                FeedType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                AuthMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DeliveryMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                AllowAnonymousCatalog = table.Column<bool>(type: "boolean", nullable: false),
                RequireAuthenticode = table.Column<bool>(type: "boolean", nullable: false),
                RequireFourEyesApproval = table.Column<bool>(type: "boolean", nullable: false),
                MirrorRehostBinaries = table.Column<bool>(type: "boolean", nullable: false),
                AllowedCidrs = table.Column<string[]>(type: "text[]", nullable: false),
                SettingsJson = table.Column<string>(type: "jsonb", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_feeds", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "groups",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Description = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                ExternalId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                IdentitySource = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_groups", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "roles",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Description = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                IsSystem = table.Column<bool>(type: "boolean", nullable: false),
                Permissions = table.Column<string[]>(type: "text[]", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_roles", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "signing_keys",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                KeyId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Algorithm = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                PublicKeyPem = table.Column<string>(type: "text", nullable: false),
                EncryptedPrivateKey = table.Column<string>(type: "text", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RotatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_signing_keys", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "upload_sessions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                FeedId = table.Column<Guid>(type: "uuid", nullable: false),
                InitiatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                FileName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                ContentType = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                ExpectedSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                StorageProvider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ProviderUploadId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                TempStorageKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                PartsJson = table.Column<string>(type: "jsonb", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_upload_sessions", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "users",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                Username = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ExternalId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                IdentitySource = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                PasswordHash = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                DeactivatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_users", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "webhooks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                EncryptedConfigJson = table.Column<string>(type: "text", nullable: false),
                SubscribedEvents = table.Column<string[]>(type: "text[]", nullable: false),
                FeedId = table.Column<Guid>(type: "uuid", nullable: true),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_webhooks", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "feed_tokens",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                FeedId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Prefix = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                Scopes = table.Column<string[]>(type: "text[]", nullable: false),
                GraceUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_feed_tokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_feed_tokens_feeds_FeedId",
                    column: x => x.FeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "packages",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                FeedId = table.Column<Guid>(type: "uuid", nullable: false),
                PackageIdentifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                DefaultName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                DefaultPublisher = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                IconBlobSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                UpstreamKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                UpstreamRef = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                CorporateOverlayJson = table.Column<string>(type: "jsonb", nullable: true),
                AllowedGroupIds = table.Column<string[]>(type: "text[]", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_packages", x => x.Id);
                table.ForeignKey(
                    name: "FK_packages_feeds_FeedId",
                    column: x => x.FeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "retention_policies",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                FeedId = table.Column<Guid>(type: "uuid", nullable: false),
                KeepLastVersions = table.Column<int>(type: "integer", nullable: true),
                MaxAgeDays = table.Column<int>(type: "integer", nullable: true),
                ProtectPinned = table.Column<bool>(type: "boolean", nullable: false),
                ProtectPublished = table.Column<bool>(type: "boolean", nullable: false),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_retention_policies", x => x.Id);
                table.ForeignKey(
                    name: "FK_retention_policies_feeds_FeedId",
                    column: x => x.FeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "virtual_feed_members",
            columns: table => new
            {
                VirtualFeedId = table.Column<Guid>(type: "uuid", nullable: false),
                TargetFeedId = table.Column<Guid>(type: "uuid", nullable: false),
                Priority = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_virtual_feed_members", x => new { x.VirtualFeedId, x.TargetFeedId });
                table.ForeignKey(
                    name: "FK_virtual_feed_members_feeds_TargetFeedId",
                    column: x => x.TargetFeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_virtual_feed_members_feeds_VirtualFeedId",
                    column: x => x.VirtualFeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "workstation_profiles",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                Slug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Description = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                DefaultFeedId = table.Column<Guid>(type: "uuid", nullable: true),
                OutputFormat = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ExtraDscResourcesJson = table.Column<string>(type: "jsonb", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_workstation_profiles", x => x.Id);
                table.ForeignKey(
                    name: "FK_workstation_profiles_feeds_DefaultFeedId",
                    column: x => x.DefaultFeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "group_members",
            columns: table => new
            {
                GroupId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                MembershipSource = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                AddedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_group_members", x => new { x.GroupId, x.UserId });
                table.ForeignKey(
                    name: "FK_group_members_groups_GroupId",
                    column: x => x.GroupId,
                    principalTable: "groups",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_group_members_users_UserId",
                    column: x => x.UserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "role_bindings",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: true),
                GroupId = table.Column<Guid>(type: "uuid", nullable: true),
                ScopeType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                FeedId = table.Column<Guid>(type: "uuid", nullable: true),
                PackagePrefix = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_role_bindings", x => x.Id);
                table.CheckConstraint("ck_role_bindings_subject_xor", "(\"UserId\" IS NOT NULL AND \"GroupId\" IS NULL) OR (\"UserId\" IS NULL AND \"GroupId\" IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_role_bindings_feeds_FeedId",
                    column: x => x.FeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_role_bindings_groups_GroupId",
                    column: x => x.GroupId,
                    principalTable: "groups",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_role_bindings_roles_RoleId",
                    column: x => x.RoleId,
                    principalTable: "roles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_role_bindings_users_UserId",
                    column: x => x.UserId,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "webhook_deliveries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                WebhookId = table.Column<Guid>(type: "uuid", nullable: false),
                EventType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                HttpStatusCode = table.Column<int>(type: "integer", nullable: true),
                Succeeded = table.Column<bool>(type: "boolean", nullable: false),
                ErrorMessage = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                AttemptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_webhook_deliveries", x => x.Id);
                table.ForeignKey(
                    name: "FK_webhook_deliveries_webhooks_WebhookId",
                    column: x => x.WebhookId,
                    principalTable: "webhooks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "package_versions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                PackageId = table.Column<Guid>(type: "uuid", nullable: false),
                Version = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                NormalizedVersion = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Channel = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                QuarantineReason = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                DefaultLocale = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                ManifestJson = table.Column<string>(type: "jsonb", nullable: false),
                SearchText = table.Column<string>(type: "text", nullable: false),
                Tags = table.Column<string[]>(type: "text[]", nullable: false),
                Monikers = table.Column<string[]>(type: "text[]", nullable: false),
                Commands = table.Column<string[]>(type: "text[]", nullable: false),
                IsPinned = table.Column<bool>(type: "boolean", nullable: false),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_package_versions", x => x.Id);
                table.ForeignKey(
                    name: "FK_package_versions_packages_PackageId",
                    column: x => x.PackageId,
                    principalTable: "packages",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "upstream_watchers",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                PackageId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                SourceUrl = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                AssetRegex = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                EncryptedSecret = table.Column<string>(type: "text", nullable: true),
                CronExpression = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                AutoPublish = table.Column<bool>(type: "boolean", nullable: false),
                LastSeenVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                LastCheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Enabled = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_upstream_watchers", x => x.Id);
                table.ForeignKey(
                    name: "FK_upstream_watchers_packages_PackageId",
                    column: x => x.PackageId,
                    principalTable: "packages",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "profile_items",
            columns: table => new
            {
                ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                PackageIdentifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                PinnedVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                Scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                SortOrder = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_profile_items", x => new { x.ProfileId, x.PackageIdentifier });
                table.ForeignKey(
                    name: "FK_profile_items_workstation_profiles_ProfileId",
                    column: x => x.ProfileId,
                    principalTable: "workstation_profiles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "installers",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                PackageVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                InstallerIdentifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                Architecture = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                InstallerType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                NestedInstallerType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                InstallerLocale = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                ExternalUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                BlobSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                InstallerSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SignatureSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                ProductCode = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                UpgradeCode = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                PackageFamilyName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                ArpEntriesJson = table.Column<string>(type: "jsonb", nullable: true),
                ExpectedReturnCodesJson = table.Column<string>(type: "jsonb", nullable: true),
                SwitchesJson = table.Column<string>(type: "jsonb", nullable: true),
                DependenciesJson = table.Column<string>(type: "jsonb", nullable: true),
                AuthenticodeJson = table.Column<string>(type: "jsonb", nullable: true),
                ScanStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                LinkHealthStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                LastCheckedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_installers", x => x.Id);
                table.ForeignKey(
                    name: "FK_installers_blobs_BlobSha256",
                    column: x => x.BlobSha256,
                    principalTable: "blobs",
                    principalColumn: "Sha256",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_installers_package_versions_PackageVersionId",
                    column: x => x.PackageVersionId,
                    principalTable: "package_versions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "version_approvals",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                PackageVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                ReviewerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Decision = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Comment = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_version_approvals", x => x.Id);
                table.ForeignKey(
                    name: "FK_version_approvals_package_versions_PackageVersionId",
                    column: x => x.PackageVersionId,
                    principalTable: "package_versions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.InsertData(
            table: "roles",
            columns: new[] { "Id", "CreatedAt", "Description", "IsSystem", "Name", "Permissions", "UpdatedAt" },
            values: new object[,]
            {
                { new Guid("01900000-0000-7000-8000-000000000001"), new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Full unrestricted system and feed administration.", true, "SuperAdmin", new[] { "system.settings.manage", "system.users.manage", "system.groups.manage", "system.roles.manage", "system.feeds.create", "system.audit.read", "system.webhooks.manage", "system.storage.manage", "system.profiles.manage", "feed.read", "feed.manage", "feed.tokens.manage", "package.upload", "package.publish", "package.approve", "package.promote", "package.quarantine", "package.delete", "mirror.import", "mirror.overlay.manage", "watcher.manage" }, new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)) },
                { new Guid("01900000-0000-7000-8000-000000000002"), new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Full management of assigned feeds, packages, tokens, mirrors, and watchers.", true, "FeedAdmin", new[] { "feed.read", "feed.manage", "feed.tokens.manage", "package.upload", "package.publish", "package.approve", "package.promote", "package.quarantine", "package.delete", "mirror.import", "mirror.overlay.manage", "watcher.manage" }, new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)) },
                { new Guid("01900000-0000-7000-8000-000000000003"), new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Upload, publish (where 4-eyes is not required), import mirrors, and manage overlays.", true, "Publisher", new[] { "feed.read", "package.upload", "package.publish", "mirror.import", "mirror.overlay.manage", "watcher.manage" }, new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)) },
                { new Guid("01900000-0000-7000-8000-000000000004"), new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Review, approve, promote, and quarantine package versions.", true, "Approver", new[] { "feed.read", "package.approve", "package.promote", "package.quarantine" }, new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)) },
                { new Guid("01900000-0000-7000-8000-000000000005"), new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Read-only access to feeds, packages, and audit logs.", true, "Auditor", new[] { "feed.read", "system.audit.read" }, new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)) },
                { new Guid("01900000-0000-7000-8000-000000000006"), new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)), "Read-only access to assigned feeds and packages.", true, "Viewer", new[] { "feed.read" }, new DateTimeOffset(new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)) }
            });

        migrationBuilder.CreateIndex(
            name: "IX_audit_events_ResourceType_ResourceId",
            table: "audit_events",
            columns: new[] { "ResourceType", "ResourceId" });

        migrationBuilder.CreateIndex(
            name: "IX_audit_events_Timestamp",
            table: "audit_events",
            column: "Timestamp");

        migrationBuilder.CreateIndex(
            name: "IX_blobs_Sha512",
            table: "blobs",
            column: "Sha512");

        migrationBuilder.CreateIndex(
            name: "IX_download_daily_stats_FeedId_Day",
            table: "download_daily_stats",
            columns: new[] { "FeedId", "Day" });

        migrationBuilder.CreateIndex(
            name: "IX_feed_tokens_FeedId",
            table: "feed_tokens",
            column: "FeedId");

        migrationBuilder.CreateIndex(
            name: "IX_feed_tokens_TokenHash",
            table: "feed_tokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_feeds_Slug",
            table: "feeds",
            column: "Slug",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_group_members_UserId",
            table: "group_members",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_groups_IdentitySource_ExternalId",
            table: "groups",
            columns: new[] { "IdentitySource", "ExternalId" },
            unique: true,
            filter: "\"ExternalId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_groups_Name",
            table: "groups",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_installers_BlobSha256",
            table: "installers",
            column: "BlobSha256");

        migrationBuilder.CreateIndex(
            name: "IX_installers_PackageFamilyName",
            table: "installers",
            column: "PackageFamilyName");

        migrationBuilder.CreateIndex(
            name: "IX_installers_PackageVersionId",
            table: "installers",
            column: "PackageVersionId");

        migrationBuilder.CreateIndex(
            name: "IX_installers_ProductCode",
            table: "installers",
            column: "ProductCode");

        migrationBuilder.CreateIndex(
            name: "IX_installers_UpgradeCode",
            table: "installers",
            column: "UpgradeCode");

        migrationBuilder.CreateIndex(
            name: "IX_package_versions_Commands",
            table: "package_versions",
            column: "Commands")
            .Annotation("Npgsql:IndexMethod", "gin");

        migrationBuilder.CreateIndex(
            name: "IX_package_versions_Monikers",
            table: "package_versions",
            column: "Monikers")
            .Annotation("Npgsql:IndexMethod", "gin");

        migrationBuilder.CreateIndex(
            name: "IX_package_versions_PackageId_Status_NormalizedVersion",
            table: "package_versions",
            columns: new[] { "PackageId", "Status", "NormalizedVersion" });

        migrationBuilder.CreateIndex(
            name: "IX_package_versions_PackageId_Version",
            table: "package_versions",
            columns: new[] { "PackageId", "Version" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_package_versions_SearchText",
            table: "package_versions",
            column: "SearchText")
            .Annotation("Npgsql:IndexMethod", "gin")
            .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

        migrationBuilder.CreateIndex(
            name: "IX_package_versions_Tags",
            table: "package_versions",
            column: "Tags")
            .Annotation("Npgsql:IndexMethod", "gin");

        migrationBuilder.CreateIndex(
            name: "IX_packages_FeedId_PackageIdentifier",
            table: "packages",
            columns: new[] { "FeedId", "PackageIdentifier" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_retention_policies_FeedId",
            table: "retention_policies",
            column: "FeedId");

        migrationBuilder.CreateIndex(
            name: "IX_role_bindings_FeedId",
            table: "role_bindings",
            column: "FeedId");

        migrationBuilder.CreateIndex(
            name: "IX_role_bindings_GroupId_ScopeType_FeedId",
            table: "role_bindings",
            columns: new[] { "GroupId", "ScopeType", "FeedId" });

        migrationBuilder.CreateIndex(
            name: "IX_role_bindings_RoleId",
            table: "role_bindings",
            column: "RoleId");

        migrationBuilder.CreateIndex(
            name: "IX_role_bindings_UserId_ScopeType_FeedId",
            table: "role_bindings",
            columns: new[] { "UserId", "ScopeType", "FeedId" });

        migrationBuilder.CreateIndex(
            name: "IX_roles_Name",
            table: "roles",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_signing_keys_KeyId",
            table: "signing_keys",
            column: "KeyId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_signing_keys_Status",
            table: "signing_keys",
            column: "Status");

        migrationBuilder.CreateIndex(
            name: "IX_upload_sessions_ExpiresAt",
            table: "upload_sessions",
            column: "ExpiresAt");

        migrationBuilder.CreateIndex(
            name: "IX_upstream_watchers_PackageId",
            table: "upstream_watchers",
            column: "PackageId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_users_IdentitySource_ExternalId",
            table: "users",
            columns: new[] { "IdentitySource", "ExternalId" },
            unique: true,
            filter: "\"ExternalId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_users_Username",
            table: "users",
            column: "Username",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_version_approvals_PackageVersionId",
            table: "version_approvals",
            column: "PackageVersionId");

        migrationBuilder.CreateIndex(
            name: "IX_virtual_feed_members_TargetFeedId",
            table: "virtual_feed_members",
            column: "TargetFeedId");

        migrationBuilder.CreateIndex(
            name: "IX_virtual_feed_members_VirtualFeedId_Priority",
            table: "virtual_feed_members",
            columns: new[] { "VirtualFeedId", "Priority" });

        migrationBuilder.CreateIndex(
            name: "IX_webhook_deliveries_AttemptedAt",
            table: "webhook_deliveries",
            column: "AttemptedAt");

        migrationBuilder.CreateIndex(
            name: "IX_webhook_deliveries_WebhookId",
            table: "webhook_deliveries",
            column: "WebhookId");

        migrationBuilder.CreateIndex(
            name: "IX_workstation_profiles_DefaultFeedId",
            table: "workstation_profiles",
            column: "DefaultFeedId");

        migrationBuilder.CreateIndex(
            name: "IX_workstation_profiles_Slug",
            table: "workstation_profiles",
            column: "Slug",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "audit_events");

        migrationBuilder.DropTable(
            name: "data_protection_keys");

        migrationBuilder.DropTable(
            name: "download_daily_stats");

        migrationBuilder.DropTable(
            name: "feed_tokens");

        migrationBuilder.DropTable(
            name: "group_members");

        migrationBuilder.DropTable(
            name: "installers");

        migrationBuilder.DropTable(
            name: "profile_items");

        migrationBuilder.DropTable(
            name: "retention_policies");

        migrationBuilder.DropTable(
            name: "role_bindings");

        migrationBuilder.DropTable(
            name: "signing_keys");

        migrationBuilder.DropTable(
            name: "upload_sessions");

        migrationBuilder.DropTable(
            name: "upstream_watchers");

        migrationBuilder.DropTable(
            name: "version_approvals");

        migrationBuilder.DropTable(
            name: "virtual_feed_members");

        migrationBuilder.DropTable(
            name: "webhook_deliveries");

        migrationBuilder.DropTable(
            name: "blobs");

        migrationBuilder.DropTable(
            name: "workstation_profiles");

        migrationBuilder.DropTable(
            name: "groups");

        migrationBuilder.DropTable(
            name: "roles");

        migrationBuilder.DropTable(
            name: "users");

        migrationBuilder.DropTable(
            name: "package_versions");

        migrationBuilder.DropTable(
            name: "webhooks");

        migrationBuilder.DropTable(
            name: "packages");

        migrationBuilder.DropTable(
            name: "feeds");

        migrationBuilder.AlterDatabase()
            .OldAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,");
    }
}
