using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rynda.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class VerifyAlertSourceAndProtectPush : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "prometheus_active_at",
                table: "observed_alerts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "prometheus_label_key",
                table: "observed_alerts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "prometheus_rule_key",
                table: "observed_alerts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "prometheus_started_at",
                table: "observed_alerts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "unknown_since",
                table: "observed_alerts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "delivered",
                table: "alert_notification_deliveries",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "prometheus_active_at",
                table: "observed_alerts");

            migrationBuilder.DropColumn(
                name: "prometheus_label_key",
                table: "observed_alerts");

            migrationBuilder.DropColumn(
                name: "prometheus_rule_key",
                table: "observed_alerts");

            migrationBuilder.DropColumn(
                name: "prometheus_started_at",
                table: "observed_alerts");

            migrationBuilder.DropColumn(
                name: "unknown_since",
                table: "observed_alerts");

            migrationBuilder.DropColumn(
                name: "delivered",
                table: "alert_notification_deliveries");
        }
    }
}
