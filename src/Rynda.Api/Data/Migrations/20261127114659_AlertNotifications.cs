using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Rynda.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AlertNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "summary",
                table: "alert_events",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "alert_notification_deliveries",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    alert_event_id = table.Column<long>(type: "bigint", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alert_notification_deliveries", x => x.id);
                    table.ForeignKey(
                        name: "fk_alert_notification_deliveries_alert_events_alert_event_id",
                        column: x => x.alert_event_id,
                        principalTable: "alert_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_alert_notification_deliveries_devices_device_id",
                        column: x => x.device_id,
                        principalTable: "devices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "alert_poll_states",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    last_successful_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    alertmanager_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alert_poll_states", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "observed_alerts",
                columns: table => new
                {
                    fingerprint = table.Column<string>(type: "text", nullable: false),
                    alert_event_id = table.Column<long>(type: "bigint", nullable: false),
                    source_starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    firing_considered = table.Column<bool>(type: "boolean", nullable: false),
                    notify_resolution = table.Column<bool>(type: "boolean", nullable: false),
                    first_missing_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_observed_alerts", x => x.fingerprint);
                    table.ForeignKey(
                        name: "fk_observed_alerts_alert_events_alert_event_id",
                        column: x => x.alert_event_id,
                        principalTable: "alert_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_alert_notification_deliveries_alert_event_id",
                table: "alert_notification_deliveries",
                column: "alert_event_id");

            migrationBuilder.CreateIndex(
                name: "ix_alert_notification_deliveries_device_id",
                table: "alert_notification_deliveries",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "ix_alert_notification_deliveries_next_attempt_at_id",
                table: "alert_notification_deliveries",
                columns: new[] { "next_attempt_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_observed_alerts_alert_event_id",
                table: "observed_alerts",
                column: "alert_event_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "alert_notification_deliveries");

            migrationBuilder.DropTable(
                name: "alert_poll_states");

            migrationBuilder.DropTable(
                name: "observed_alerts");

            migrationBuilder.DropColumn(
                name: "summary",
                table: "alert_events");
        }
    }
}
