using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rynda.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class PushKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "push_key",
                table: "devices",
                type: "bytea",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "push_key",
                table: "devices");
        }
    }
}
