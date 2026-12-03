using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Intellifer.Hub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InsightReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "insight_report_id",
                table: "outbound_messages",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "insight_reports",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    report_id = table.Column<Guid>(type: "uuid", nullable: false),
                    resend = table.Column<int>(type: "integer", nullable: false),
                    kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    period_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    recipient_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    recipient_email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: false),
                    summary = table.Column<string>(type: "text", nullable: false),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    content_type = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    content = table.Column<byte[]>(type: "bytea", nullable: true),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    note = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_insight_reports", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_outbound_messages_insight_report_id",
                table: "outbound_messages",
                column: "insight_report_id");

            migrationBuilder.CreateIndex(
                name: "ux_insight_reports_delivery",
                table: "insight_reports",
                columns: new[] { "report_id", "resend" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_outbound_messages_insight_reports_insight_report_id",
                table: "outbound_messages",
                column: "insight_report_id",
                principalTable: "insight_reports",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_outbound_messages_insight_reports_insight_report_id",
                table: "outbound_messages");

            migrationBuilder.DropTable(
                name: "insight_reports");

            migrationBuilder.DropIndex(
                name: "ix_outbound_messages_insight_report_id",
                table: "outbound_messages");

            migrationBuilder.DropColumn(
                name: "insight_report_id",
                table: "outbound_messages");
        }
    }
}
