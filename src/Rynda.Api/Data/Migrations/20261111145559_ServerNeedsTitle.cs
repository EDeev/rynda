using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rynda.Api.Data.Migrations
{
    /* Признак «нужно название» у сервера, добавленного из мониторинга. Начальные серверы убраны из модели (HasData), но
       строки в базе остаются: EF предложил DeleteData/InsertData — вычищено вручную, список правит владелец через API */
    /// <inheritdoc />
    public partial class ServerNeedsTitle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "needs_title",
                table: "servers",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "needs_title",
                table: "servers");
        }
    }
}
