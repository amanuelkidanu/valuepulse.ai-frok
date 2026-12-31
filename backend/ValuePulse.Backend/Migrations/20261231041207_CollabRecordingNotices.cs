using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ValuePulse.Backend.API.Migrations
{
    /// <inheritdoc />
    public partial class CollabRecordingNotices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NoticeConfirmedAt",
                table: "CollabRecordings",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "NoticeConfirmedBy",
                table: "CollabRecordings",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CollabRecordingNotices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CompanyId = table.Column<long>(type: "bigint", nullable: false),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Wording = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RecordingId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CollabRecordingNotices", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CollabRecordingNotices_CompanyId_UserId_ConfirmedAt",
                table: "CollabRecordingNotices",
                columns: new[] { "CompanyId", "UserId", "ConfirmedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CollabRecordingNotices_RecordingId",
                table: "CollabRecordingNotices",
                column: "RecordingId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CollabRecordingNotices");

            migrationBuilder.DropColumn(
                name: "NoticeConfirmedAt",
                table: "CollabRecordings");

            migrationBuilder.DropColumn(
                name: "NoticeConfirmedBy",
                table: "CollabRecordings");
        }
    }
}
