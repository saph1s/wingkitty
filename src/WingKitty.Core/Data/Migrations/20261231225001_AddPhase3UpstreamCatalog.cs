using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WingKitty.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20261231225001_AddPhase3UpstreamCatalog : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "upstream_catalog_entries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                SourceName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                PackageIdentifier = table.Column<string>(type: "citext", maxLength: 128, nullable: false),
                Name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Publisher = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Moniker = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                LatestVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                Versions = table.Column<string[]>(type: "text[]", nullable: false),
                Tags = table.Column<string[]>(type: "text[]", nullable: false),
                Commands = table.Column<string[]>(type: "text[]", nullable: false),
                SearchText = table.Column<string>(type: "text", nullable: false),
                SyncedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_upstream_catalog_entries", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "upstream_sync_states",
            columns: table => new
            {
                SourceName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SourceUrl = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                ETag = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                LastModifiedHeader = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                LastAttemptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSucceededAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                PackageCount = table.Column<int>(type: "integer", nullable: false),
                LastError = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_upstream_sync_states", x => x.SourceName);
            });

        migrationBuilder.CreateIndex(
            name: "IX_upstream_catalog_entries_Commands",
            table: "upstream_catalog_entries",
            column: "Commands")
            .Annotation("Npgsql:IndexMethod", "gin");

        migrationBuilder.CreateIndex(
            name: "IX_upstream_catalog_entries_SearchText",
            table: "upstream_catalog_entries",
            column: "SearchText")
            .Annotation("Npgsql:IndexMethod", "gin")
            .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

        migrationBuilder.CreateIndex(
            name: "IX_upstream_catalog_entries_SourceName_PackageIdentifier",
            table: "upstream_catalog_entries",
            columns: new[] { "SourceName", "PackageIdentifier" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_upstream_catalog_entries_Tags",
            table: "upstream_catalog_entries",
            column: "Tags")
            .Annotation("Npgsql:IndexMethod", "gin");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "upstream_catalog_entries");

        migrationBuilder.DropTable(
            name: "upstream_sync_states");
    }
}
