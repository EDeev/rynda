using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rynda.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class IncidentsProjection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_incidents_open_key",
                table: "incidents");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "confirmed_at",
                table: "incidents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "merged_into_id",
                table: "incidents",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "first_successful_at",
                table: "alert_poll_states",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE alert_poll_states SET first_successful_at = LEAST(
                    last_successful_at,
                    COALESCE((SELECT min(received_at) FROM alert_events), last_successful_at),
                    COALESCE((SELECT min(started_at) FROM data_gaps), last_successful_at));
                ALTER TABLE alert_poll_states ALTER COLUMN first_successful_at SET NOT NULL;
                UPDATE incidents SET confirmed_at = resolved_at WHERE resolved_at IS NOT NULL;
                """);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_seen_at",
                table: "alert_events",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "incident_occurrences",
                columns: table => new
                {
                    source_event_id = table.Column<long>(type: "bigint", nullable: false),
                    incident_id = table.Column<long>(type: "bigint", nullable: false),
                    target_host = table.Column<string>(type: "text", nullable: true),
                    signal = table.Column<int>(type: "integer", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    seen_through = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    confirmed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_incident_occurrences", x => x.source_event_id);
                    table.ForeignKey(
                        name: "fk_incident_occurrences_alert_events_source_event_id",
                        column: x => x.source_event_id,
                        principalTable: "alert_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_incident_occurrences_incidents_incident_id",
                        column: x => x.incident_id,
                        principalTable: "incidents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "incident_projection_states",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    last_event_id = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_incident_projection_states", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_incidents_key_resolved_at",
                table: "incidents",
                columns: new[] { "key", "resolved_at" },
                filter: "merged_into_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_incidents_merged_into_id",
                table: "incidents",
                column: "merged_into_id");

            migrationBuilder.CreateIndex(
                name: "ix_incident_occurrences_incident_id",
                table: "incident_occurrences",
                column: "incident_id");

            migrationBuilder.CreateIndex(
                name: "ix_incident_occurrences_target_host_started_at",
                table: "incident_occurrences",
                columns: new[] { "target_host", "started_at" });

            migrationBuilder.AddForeignKey(
                name: "fk_incidents_incidents_merged_into_id",
                table: "incidents",
                column: "merged_into_id",
                principalTable: "incidents",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_incidents_incidents_merged_into_id",
                table: "incidents");

            migrationBuilder.DropTable(
                name: "incident_occurrences");

            migrationBuilder.DropTable(
                name: "incident_projection_states");

            migrationBuilder.DropIndex(
                name: "ix_incidents_key_resolved_at",
                table: "incidents");

            migrationBuilder.DropIndex(
                name: "ix_incidents_merged_into_id",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "confirmed_at",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "merged_into_id",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "first_successful_at",
                table: "alert_poll_states");

            migrationBuilder.DropColumn(
                name: "last_seen_at",
                table: "alert_events");

            migrationBuilder.CreateIndex(
                name: "ux_incidents_open_key",
                table: "incidents",
                column: "key",
                unique: true,
                filter: "resolved_at IS NULL");
        }
    }
}
