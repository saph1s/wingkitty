using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WingKitty.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20270101014108_AddPhase3AuditFollowUps : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "LockToken",
            table: "upstream_sync_states",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LockedUntil",
            table: "upstream_sync_states",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "Name",
            table: "gitops_repositories",
            type: "citext",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AddCheckConstraint(
            name: "ck_role_bindings_scope_consistency",
            table: "role_bindings",
            sql: "(\"ScopeType\" = 'Global' AND \"FeedId\" IS NULL AND \"PackagePrefix\" IS NULL) OR (\"ScopeType\" = 'Feed' AND \"FeedId\" IS NOT NULL AND \"PackagePrefix\" IS NULL) OR (\"ScopeType\" = 'PackagePrefix' AND \"FeedId\" IS NOT NULL AND \"PackagePrefix\" IS NOT NULL AND btrim(\"PackagePrefix\") <> '')");

        migrationBuilder.CreateIndex(
            name: "IX_installers_LastCheckedAt",
            table: "installers",
            column: "LastCheckedAt",
            filter: "\"BlobSha256\" IS NULL AND \"ExternalUrl\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_role_bindings_scope_consistency",
            table: "role_bindings");

        migrationBuilder.DropIndex(
            name: "IX_installers_LastCheckedAt",
            table: "installers");

        migrationBuilder.DropColumn(
            name: "LockToken",
            table: "upstream_sync_states");

        migrationBuilder.DropColumn(
            name: "LockedUntil",
            table: "upstream_sync_states");

        migrationBuilder.AlterColumn<string>(
            name: "Name",
            table: "gitops_repositories",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "citext",
            oldMaxLength: 128);
    }
}
