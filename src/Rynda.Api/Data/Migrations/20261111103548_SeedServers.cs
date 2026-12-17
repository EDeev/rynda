using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rynda.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class SeedServers : Migration
    {
        /* Раньше здесь записывались серверы автора. С 2.0 новая установка пустая: серверы приходят из мониторинга или
           добавляются в приложении. У кого миграция уже применена, строки остаются: она больше не выполняется */
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) { }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) { }
    }
}
