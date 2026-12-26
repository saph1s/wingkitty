using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WingKitty.Core.Data.Migrations;

/// <inheritdoc />
public partial class _20261226035427_UseCitextForCaseInsensitiveKeys : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:citext", ",,")
            .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,")
            .OldAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,");

        migrationBuilder.AlterColumn<string>(
            name: "Username",
            table: "users",
            type: "citext",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "Name",
            table: "roles",
            type: "citext",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "PackageIdentifier",
            table: "profile_items",
            type: "citext",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "PackageIdentifier",
            table: "packages",
            type: "citext",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "Name",
            table: "groups",
            type: "citext",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,")
            .OldAnnotation("Npgsql:PostgresExtension:citext", ",,")
            .OldAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,");

        migrationBuilder.AlterColumn<string>(
            name: "Username",
            table: "users",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "citext",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "Name",
            table: "roles",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "citext",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "PackageIdentifier",
            table: "profile_items",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "citext",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "PackageIdentifier",
            table: "packages",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "citext",
            oldMaxLength: 128);

        migrationBuilder.AlterColumn<string>(
            name: "Name",
            table: "groups",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "citext",
            oldMaxLength: 128);
    }
}
