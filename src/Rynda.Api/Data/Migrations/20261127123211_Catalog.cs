using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rynda.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Catalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_catalog_items_updated_at",
                table: "catalog_items");

            migrationBuilder.AddColumn<long>(
                name: "change_seq",
                table: "catalog_items",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "check_kind",
                table: "catalog_items",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "check_target",
                table: "catalog_items",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "create_fingerprint",
                table: "catalog_items",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "change_seq",
                table: "catalog_groups",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "code",
                table: "catalog_groups",
                type: "character varying(48)",
                maxLength: 48,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<byte[]>(
                name: "create_fingerprint",
                table: "catalog_groups",
                type: "bytea",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "catalog_clock",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    cursor = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_catalog_clock", x => x.id);
                    table.CheckConstraint("ck_catalog_clock_singleton", "id = 1");
                });

            /* Сохраняем прежние даты и положительные версии. Курсор охватывает и строки,
               уже удалённые мягко. Коды существующих групп не пересекаются с кодами панели. */
            migrationBuilder.Sql("""
                WITH existing AS (
                    SELECT id, false AS is_item FROM catalog_groups
                    UNION ALL
                    SELECT id, true AS is_item FROM catalog_items
                ), ranked AS (
                    SELECT id, is_item, row_number() OVER (ORDER BY is_item, id) AS seq FROM existing
                ), changed_groups AS (
                    UPDATE catalog_groups AS g
                    SET change_seq = ranked.seq, code = 'group-' || g.id::text, version = GREATEST(g.version, 1)
                    FROM ranked WHERE NOT ranked.is_item AND g.id = ranked.id
                ), changed_items AS (
                    UPDATE catalog_items AS i
                    SET change_seq = ranked.seq, version = GREATEST(i.version, 1)
                    FROM ranked WHERE ranked.is_item AND i.id = ranked.id
                )
                INSERT INTO catalog_clock (id, cursor) SELECT 1, count(*) FROM ranked;

                ALTER TABLE catalog_groups ALTER COLUMN change_seq DROP DEFAULT, ALTER COLUMN code DROP DEFAULT;
                ALTER TABLE catalog_items ALTER COLUMN change_seq DROP DEFAULT;
                """);

            foreach (var group in CatalogPanelSeed.Groups)
            {
                // При повторной миграции после отката возвращаем код, сохраняя правки в оставшихся полях.
                migrationBuilder.Sql($"""
                    UPDATE catalog_groups SET code = {Literal(group.Code)} WHERE id = '{group.Id}';
                    """);
            }

            migrationBuilder.CreateIndex(
                name: "ix_catalog_items_change_seq",
                table: "catalog_items",
                column: "change_seq");

            migrationBuilder.CreateIndex(
                name: "ix_catalog_groups_change_seq",
                table: "catalog_groups",
                column: "change_seq");

            migrationBuilder.CreateIndex(
                name: "ix_catalog_groups_code",
                table: "catalog_groups",
                column: "code",
                unique: true);

            /* Ранний триггер берёт тот же замок, что CRUD, до блокировки записей.
               Построчный триггер охватывает и пакетные UPDATE, которые обходят EF. */
            migrationBuilder.Sql("""
                CREATE FUNCTION catalog_lock_changes() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM id FROM catalog_clock WHERE id = 1 FOR UPDATE;
                    RETURN NULL;
                END;
                $$;

                CREATE FUNCTION catalog_stamp_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    UPDATE catalog_clock SET cursor = cursor + 1 WHERE id = 1 RETURNING cursor INTO NEW.change_seq;
                    NEW.version = CASE WHEN TG_OP = 'INSERT' THEN 1 ELSE OLD.version + 1 END;
                    NEW.updated_at = clock_timestamp();
                    RETURN NEW;
                END;
                $$;

                CREATE TRIGGER catalog_groups_lock_changes BEFORE INSERT OR UPDATE ON catalog_groups
                    FOR EACH STATEMENT EXECUTE FUNCTION catalog_lock_changes();
                CREATE TRIGGER catalog_items_lock_changes BEFORE INSERT OR UPDATE ON catalog_items
                    FOR EACH STATEMENT EXECUTE FUNCTION catalog_lock_changes();

                CREATE TRIGGER catalog_groups_stamp_change BEFORE INSERT OR UPDATE ON catalog_groups
                    FOR EACH ROW EXECUTE FUNCTION catalog_stamp_change();
                CREATE TRIGGER catalog_items_stamp_change BEFORE INSERT OR UPDATE ON catalog_items
                    FOR EACH ROW EXECUTE FUNCTION catalog_stamp_change();
                """);

            foreach (var group in CatalogPanelSeed.Groups)
            {
                migrationBuilder.Sql($"""
                    INSERT INTO catalog_groups (id, code, title, sort)
                    SELECT '{group.Id}', {Literal(group.Code)}, {Literal(group.Title)}, {group.Sort}
                    WHERE NOT EXISTS (SELECT 1 FROM catalog_groups WHERE id = '{group.Id}');
                    """);
            }

            foreach (var item in CatalogPanelSeed.Items)
            {
                migrationBuilder.Sql($"""
                    INSERT INTO catalog_items (id, group_id, title, url, sort, tags, check_kind, check_target)
                    SELECT '{item.Id}', '{item.GroupId}', {Literal(item.Title)}, {Literal(item.Url)}, {item.Sort},
                        ARRAY[]::text[], {Literal(item.CheckKind)}, {Literal(item.CheckTarget)}
                    WHERE NOT EXISTS (SELECT 1 FROM catalog_items WHERE id = '{item.Id}');
                    """);
            }
        }

        static string Literal(string value) => value is null ? "NULL" : "'" + value.Replace("'", "''") + "'";

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Откат схемы сохраняет ссылки и группы, включая изменения владельца.
            migrationBuilder.Sql("""
                DROP TRIGGER catalog_groups_stamp_change ON catalog_groups;
                DROP TRIGGER catalog_items_stamp_change ON catalog_items;
                DROP TRIGGER catalog_groups_lock_changes ON catalog_groups;
                DROP TRIGGER catalog_items_lock_changes ON catalog_items;
                DROP FUNCTION catalog_stamp_change();
                DROP FUNCTION catalog_lock_changes();
                """);

            migrationBuilder.DropTable(
                name: "catalog_clock");

            migrationBuilder.DropIndex(
                name: "ix_catalog_items_change_seq",
                table: "catalog_items");

            migrationBuilder.DropIndex(
                name: "ix_catalog_groups_change_seq",
                table: "catalog_groups");

            migrationBuilder.DropIndex(
                name: "ix_catalog_groups_code",
                table: "catalog_groups");

            migrationBuilder.DropColumn(
                name: "change_seq",
                table: "catalog_items");

            migrationBuilder.DropColumn(
                name: "check_kind",
                table: "catalog_items");

            migrationBuilder.DropColumn(
                name: "check_target",
                table: "catalog_items");

            migrationBuilder.DropColumn(
                name: "create_fingerprint",
                table: "catalog_items");

            migrationBuilder.DropColumn(
                name: "change_seq",
                table: "catalog_groups");

            migrationBuilder.DropColumn(
                name: "code",
                table: "catalog_groups");

            migrationBuilder.DropColumn(
                name: "create_fingerprint",
                table: "catalog_groups");

            migrationBuilder.CreateIndex(
                name: "ix_catalog_items_updated_at",
                table: "catalog_items",
                column: "updated_at");
        }
    }
}
