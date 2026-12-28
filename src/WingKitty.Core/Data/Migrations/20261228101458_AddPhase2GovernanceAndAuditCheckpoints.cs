using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WingKitty.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20261228101458_AddPhase2GovernanceAndAuditCheckpoints : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_webhook_deliveries_WebhookId",
            table: "webhook_deliveries");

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
