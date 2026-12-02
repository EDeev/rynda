using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Rynda.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class SeedServers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "servers",
                columns: new[] { "name", "hidden", "sort", "title" },
                values: new object[,]
                {
                    { "ams", false, 2, "Амстердам" },
                    { "dorm", false, 5, "Домашний сервер" },
                    { "msk", false, 4, "Москва" },
                    { "prg", false, 3, "Прага" },
                    { "spb", false, 1, "Санкт-Петербург" }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "servers",
                keyColumn: "name",
                keyValue: "ams");

            migrationBuilder.DeleteData(
                table: "servers",
                keyColumn: "name",
                keyValue: "dorm");

            migrationBuilder.DeleteData(
                table: "servers",
                keyColumn: "name",
                keyValue: "msk");

            migrationBuilder.DeleteData(
                table: "servers",
                keyColumn: "name",
                keyValue: "prg");

            migrationBuilder.DeleteData(
                table: "servers",
                keyColumn: "name",
                keyValue: "spb");
        }
    }
}
