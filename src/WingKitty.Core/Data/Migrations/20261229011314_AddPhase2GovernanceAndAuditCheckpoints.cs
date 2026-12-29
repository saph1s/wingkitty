using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WingKitty.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20261229011314_AddPhase2GovernanceAndAuditCheckpoints : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_webhook_deliveries_WebhookId",
            table: "webhook_deliveries");

        migrationBuilder.AddColumn<uint>(
            name: "xmin",
            table: "package_versions",
            type: "xid",
            rowVersion: true,
            nullable: false,
            defaultValue: 0u);

        migrationBuilder.AddColumn<string[]>(
            name: "AllowedAuthenticodeThumbprints",
            table: "feeds",
            type: "text[]",
            nullable: false,
            defaultValue: new string[0]);

        migrationBuilder.AddColumn<bool>(
            name: "IsImmutable",
            table: "feeds",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<long>(
            name: "SequenceNumber",
            table: "audit_events",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        // Backfill dense sequential numbers for any pre-existing Phase 1 audit_events rows
        // before creating the unique IX_audit_events_SequenceNumber index.
        migrationBuilder.Sql(
            """
            WITH numbered AS (
                SELECT "Id", ROW_NUMBER() OVER (ORDER BY "Timestamp" ASC, "Id" ASC) AS seq
                FROM audit_events
            )
            UPDATE audit_events ae
            SET "SequenceNumber" = numbered.seq
            FROM numbered
            WHERE ae."Id" = numbered."Id";
            """);

        migrationBuilder.CreateTable(
            name: "audit_checkpoints",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                FromEventId = table.Column<Guid>(type: "uuid", nullable: true),
                ToEventId = table.Column<Guid>(type: "uuid", nullable: false),
                EventCount = table.Column<int>(type: "integer", nullable: false),
                HeadHashSha512 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                SigningKeyId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Algorithm = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SignatureBase64 = table.Column<string>(type: "text", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_audit_checkpoints", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "feed_blobs",
            columns: table => new
            {
                FeedId = table.Column<Guid>(type: "uuid", nullable: false),
                BlobSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_feed_blobs", x => new { x.FeedId, x.BlobSha256 });
                table.ForeignKey(
                    name: "FK_feed_blobs_blobs_BlobSha256",
                    column: x => x.BlobSha256,
                    principalTable: "blobs",
                    principalColumn: "Sha256",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_feed_blobs_feeds_FeedId",
                    column: x => x.FeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_webhooks_Enabled_FeedId",
            table: "webhooks",
            columns: new[] { "Enabled", "FeedId" });

        migrationBuilder.CreateIndex(
            name: "IX_webhooks_FeedId",
            table: "webhooks",
            column: "FeedId");

        migrationBuilder.CreateIndex(
            name: "IX_webhook_deliveries_WebhookId_AttemptedAt",
            table: "webhook_deliveries",
            columns: new[] { "WebhookId", "AttemptedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_package_versions_Status_CreatedAt",
            table: "package_versions",
            columns: new[] { "Status", "CreatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_audit_events_Action_SequenceNumber",
            table: "audit_events",
            columns: new[] { "Action", "SequenceNumber" });

        migrationBuilder.CreateIndex(
            name: "IX_audit_events_SequenceNumber",
            table: "audit_events",
            column: "SequenceNumber",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_audit_checkpoints_CreatedAt",
            table: "audit_checkpoints",
            column: "CreatedAt");

        migrationBuilder.CreateIndex(
            name: "IX_audit_checkpoints_SigningKeyId",
            table: "audit_checkpoints",
            column: "SigningKeyId");

        migrationBuilder.CreateIndex(
            name: "IX_audit_checkpoints_ToEventId",
            table: "audit_checkpoints",
            column: "ToEventId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_feed_blobs_BlobSha256",
            table: "feed_blobs",
            column: "BlobSha256");

        // Backfill feed_blobs associations for all existing installer and package-icon blobs
        // so upgraded Phase 1 databases retain seamless access under feed-scoped CAS checks.
        migrationBuilder.Sql(
            """
            INSERT INTO feed_blobs ("FeedId", "BlobSha256", "CreatedAt")
            SELECT DISTINCT p."FeedId", i."BlobSha256", COALESCE(pv."CreatedAt", NOW())
            FROM installers i
            INNER JOIN package_versions pv ON pv."Id" = i."PackageVersionId"
            INNER JOIN packages p ON p."Id" = pv."PackageId"
            WHERE i."BlobSha256" IS NOT NULL
            ON CONFLICT ("FeedId", "BlobSha256") DO NOTHING;

            INSERT INTO feed_blobs ("FeedId", "BlobSha256", "CreatedAt")
            SELECT DISTINCT p."FeedId", p."IconBlobSha256", p."CreatedAt"
            FROM packages p
            INNER JOIN blobs b ON b."Sha256" = p."IconBlobSha256"
            WHERE p."IconBlobSha256" IS NOT NULL
            ON CONFLICT ("FeedId", "BlobSha256") DO NOTHING;
            """);

        migrationBuilder.AddForeignKey(
            name: "FK_webhooks_feeds_FeedId",
            table: "webhooks",
            column: "FeedId",
            principalTable: "feeds",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_webhooks_feeds_FeedId",
            table: "webhooks");

        migrationBuilder.DropTable(
            name: "audit_checkpoints");

        migrationBuilder.DropTable(
            name: "feed_blobs");

        migrationBuilder.DropIndex(
            name: "IX_webhooks_Enabled_FeedId",
            table: "webhooks");

        migrationBuilder.DropIndex(
            name: "IX_webhooks_FeedId",
            table: "webhooks");

        migrationBuilder.DropIndex(
            name: "IX_webhook_deliveries_WebhookId_AttemptedAt",
            table: "webhook_deliveries");

        migrationBuilder.DropIndex(
            name: "IX_package_versions_Status_CreatedAt",
            table: "package_versions");

        migrationBuilder.DropIndex(
            name: "IX_audit_events_Action_SequenceNumber",
            table: "audit_events");

        migrationBuilder.DropIndex(
            name: "IX_audit_events_SequenceNumber",
            table: "audit_events");

        migrationBuilder.DropColumn(
            name: "xmin",
            table: "package_versions");

        migrationBuilder.DropColumn(
            name: "AllowedAuthenticodeThumbprints",
            table: "feeds");

        migrationBuilder.DropColumn(
            name: "IsImmutable",
            table: "feeds");

        migrationBuilder.DropColumn(
            name: "SequenceNumber",
            table: "audit_events");

        migrationBuilder.CreateIndex(
            name: "IX_webhook_deliveries_WebhookId",
            table: "webhook_deliveries",
            column: "WebhookId");
    }
}
