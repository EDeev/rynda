using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rynda.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Watches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "adopted",
                table: "catalog_items",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "managed",
                table: "catalog_items",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "watches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    title = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    target = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    status = table.Column<int>(type: "integer", nullable: true),
                    word = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    every_seconds = table.Column<int>(type: "integer", nullable: true),
                    server = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    db_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    db_user = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    db_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    db_tls = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    db_warn_percent = table.Column<int>(type: "integer", nullable: true),
                    secret = table.Column<byte[]>(type: "bytea", nullable: true),
                    secret_file = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    managed = table.Column<bool>(type: "boolean", nullable: false),
                    adopted = table.Column<bool>(type: "boolean", nullable: false),
                    version = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_watches", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_watches_kind_target",
                table: "watches",
                columns: new[] { "kind", "target" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_watches_server",
                table: "watches",
                column: "server",
                unique: true,
                filter: "server IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "watches");

            migrationBuilder.DropColumn(
                name: "adopted",
                table: "catalog_items");

            migrationBuilder.DropColumn(
                name: "managed",
                table: "catalog_items");
        }
    }
}
