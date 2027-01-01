using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WingKitty.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20261231230151_AddPhase3GitOpsRepositories : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "gitops_repositories",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                FeedId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                RepositoryUrl = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                Branch = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                ManifestsPath = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                EncryptedWebhookSecret = table.Column<string>(type: "text", nullable: false),
                EncryptedAccessToken = table.Column<string>(type: "text", nullable: true),
                AutoPublish = table.Column<bool>(type: "boolean", nullable: false),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                LastCommitSha = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                LastSyncedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastStatus = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_gitops_repositories", x => x.Id);
                table.ForeignKey(
                    name: "FK_gitops_repositories_feeds_FeedId",
                    column: x => x.FeedId,
                    principalTable: "feeds",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_gitops_repositories_FeedId_Name",
            table: "gitops_repositories",
            columns: new[] { "FeedId", "Name" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "gitops_repositories");
    }
}
