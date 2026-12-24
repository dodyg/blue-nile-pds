using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueNilePds.Pds.ActorStore.Migrations
{
    /// <inheritdoc />
    public partial class SpaceCredentialRevocations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Stream snapshots from an open read transaction without blocking writers.
            migrationBuilder.Sql("PRAGMA journal_mode = WAL;", suppressTransaction: true);

            migrationBuilder.CreateTable(
                name: "space_credential_revocation",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    CredentialId = table.Column<string>(type: "TEXT", nullable: false),
                    Expires = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_credential_revocation", x => new { x.Space, x.CredentialId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_space_credential_revocation_Expires",
                table: "space_credential_revocation",
                column: "Expires");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "space_credential_revocation");
        }
    }
}
