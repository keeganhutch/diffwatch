using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DiffWatch.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "alert_deliveries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    check_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    watch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    alert_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    recipient_email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    attempt_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_alert_deliveries", x => x.id);
                    table.CheckConstraint("ck_alert_deliveries_alert_type", "alert_type IN ('change', 'auto_paused')");
                    table.CheckConstraint("ck_alert_deliveries_attempt_count", "attempt_count >= 0");
                    table.CheckConstraint("ck_alert_deliveries_status", "status IN ('pending', 'sent', 'failed')");
                });

            migrationBuilder.CreateTable(
                name: "check_runs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    watch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    pixel_diff_percent = table.Column<double>(type: "double precision", nullable: true),
                    snapshot_path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    diff_image_path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    extracted_text = table.Column<string>(type: "text", nullable: true),
                    text_diff_json = table.Column<string>(type: "jsonb", nullable: true),
                    ai_summary = table.Column<string>(type: "text", nullable: true),
                    ai_should_alert = table.Column<bool>(type: "boolean", nullable: true),
                    error_message = table.Column<string>(type: "text", nullable: true),
                    duration_ms = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_check_runs", x => x.id);
                    table.CheckConstraint("ck_check_runs_duration_ms", "duration_ms >= 0");
                    table.CheckConstraint("ck_check_runs_status", "status IN ('baseline', 'unchanged', 'changed', 'changed_filtered', 'failed')");
                });

            migrationBuilder.CreateTable(
                name: "watches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    selector_mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    crop_x = table.Column<int>(type: "integer", nullable: true),
                    crop_y = table.Column<int>(type: "integer", nullable: true),
                    crop_w = table.Column<int>(type: "integer", nullable: true),
                    crop_h = table.Column<int>(type: "integer", nullable: true),
                    css_selector = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    settle_delay_ms = table.Column<int>(type: "integer", nullable: false, defaultValue: 1500),
                    pixel_threshold_percent = table.Column<double>(type: "double precision", nullable: false, defaultValue: 0.10000000000000001),
                    enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    interval_minutes = table.Column<int>(type: "integer", nullable: false, defaultValue: 5),
                    next_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    manual_trigger_requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    locked_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    baseline_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    baseline_snapshot_path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    baseline_text = table.Column<string>(type: "text", nullable: true),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ai_prompt = table.Column<string>(type: "text", nullable: true),
                    recipient_email_override = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_watches", x => x.id);
                    table.CheckConstraint("ck_watches_consecutive_failures", "consecutive_failures >= 0");
                    table.CheckConstraint("ck_watches_interval_minutes", "interval_minutes >= 1");
                    table.CheckConstraint("ck_watches_pixel_threshold_percent", "pixel_threshold_percent >= 0 AND pixel_threshold_percent <= 100");
                    table.CheckConstraint("ck_watches_selector_mode", "selector_mode IN ('box', 'css')");
                    table.CheckConstraint("ck_watches_settle_delay_ms", "settle_delay_ms >= 0");
                    table.ForeignKey(
                        name: "fk_watches_baseline_run_id",
                        column: x => x.baseline_run_id,
                        principalTable: "check_runs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "ix_alert_deliveries_check_run_id",
                table: "alert_deliveries",
                column: "check_run_id");

            migrationBuilder.CreateIndex(
                name: "ix_alert_deliveries_status_next_attempt_at",
                table: "alert_deliveries",
                columns: new[] { "status", "next_attempt_at" });

            migrationBuilder.CreateIndex(
                name: "ix_alert_deliveries_watch_id",
                table: "alert_deliveries",
                column: "watch_id");

            migrationBuilder.CreateIndex(
                name: "ix_check_runs_watch_id_created_at",
                table: "check_runs",
                columns: new[] { "watch_id", "created_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_watches_baseline_run_id",
                table: "watches",
                column: "baseline_run_id");

            migrationBuilder.CreateIndex(
                name: "ix_watches_enabled_next_run_at",
                table: "watches",
                columns: new[] { "enabled", "next_run_at" });

            migrationBuilder.CreateIndex(
                name: "ix_watches_manual_trigger_requested_at",
                table: "watches",
                column: "manual_trigger_requested_at",
                filter: "manual_trigger_requested_at IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "fk_alert_deliveries_check_run_id",
                table: "alert_deliveries",
                column: "check_run_id",
                principalTable: "check_runs",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_alert_deliveries_watch_id",
                table: "alert_deliveries",
                column: "watch_id",
                principalTable: "watches",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_check_runs_watch_id",
                table: "check_runs",
                column: "watch_id",
                principalTable: "watches",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_watches_baseline_run_id",
                table: "watches");

            migrationBuilder.DropTable(
                name: "alert_deliveries");

            migrationBuilder.DropTable(
                name: "check_runs");

            migrationBuilder.DropTable(
                name: "watches");
        }
    }
}
