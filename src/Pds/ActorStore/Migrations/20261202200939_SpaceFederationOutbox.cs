using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueNilePds.Pds.ActorStore.Migrations
{
    /// <inheritdoc />
    public partial class SpaceFederationOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Attempts",
                table: "space_writer_notification",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "NextAttempt",
                table: "space_writer_notification",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<Guid>(
                name: "Version",
                table: "space_registration",
                type: "TEXT",
                nullable: false,
                defaultValue: Guid.Empty);

            migrationBuilder.CreateTable(
                name: "space_sync_delivery",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Rev = table.Column<string>(type: "TEXT", nullable: false),
                    Endpoint = table.Column<string>(type: "TEXT", nullable: false),
                    Token = table.Column<string>(type: "TEXT", nullable: false),
                    UpdateJson = table.Column<string>(type: "TEXT", nullable: false),
                    Deleted = table.Column<bool>(type: "INTEGER", nullable: false),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    NextAttempt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_sync_delivery", x => new { x.Space, x.Rev, x.Endpoint, x.Token });
                });

            migrationBuilder.CreateIndex(
                name: "IX_space_writer_notification_NextAttempt",
                table: "space_writer_notification",
                column: "NextAttempt");

            migrationBuilder.CreateIndex(
                name: "IX_space_sync_delivery_NextAttempt",
                table: "space_sync_delivery",
                column: "NextAttempt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Version",
                table: "space_registration");

            migrationBuilder.DropTable(
                name: "space_sync_delivery");

            migrationBuilder.DropIndex(
                name: "IX_space_writer_notification_NextAttempt",
                table: "space_writer_notification");

            migrationBuilder.DropColumn(
                name: "Attempts",
                table: "space_writer_notification");

            migrationBuilder.DropColumn(
                name: "NextAttempt",
                table: "space_writer_notification");
        }
    }
}
