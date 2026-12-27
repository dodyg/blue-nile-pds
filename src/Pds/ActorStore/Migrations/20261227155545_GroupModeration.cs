using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueNilePds.Pds.ActorStore.Migrations
{
    /// <inheritdoc />
    public partial class GroupModeration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "group_mod_event",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    Subject = table.Column<string>(type: "TEXT", nullable: false),
                    Cid = table.Column<string>(type: "TEXT", nullable: true),
                    Account = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    Type = table.Column<string>(type: "TEXT", nullable: false),
                    Json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_mod_event", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "group_mod_subject",
                columns: table => new
                {
                    Subject = table.Column<string>(type: "TEXT", nullable: false),
                    Cid = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<string>(type: "TEXT", nullable: false),
                    ReportCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Tags = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_mod_subject", x => x.Subject);
                });

            migrationBuilder.CreateIndex(
                name: "IX_group_mod_event_Account",
                table: "group_mod_event",
                column: "Account");

            migrationBuilder.CreateIndex(
                name: "IX_group_mod_event_CreatedBy",
                table: "group_mod_event",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_group_mod_event_Subject",
                table: "group_mod_event",
                column: "Subject");

            migrationBuilder.CreateIndex(
                name: "IX_group_mod_subject_CreatedAt",
                table: "group_mod_subject",
                column: "CreatedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "group_mod_event");

            migrationBuilder.DropTable(
                name: "group_mod_subject");
        }
    }
}
