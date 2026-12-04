using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueNilePds.Pds.ActorStore.Migrations
{
    /// <inheritdoc />
    public partial class SpaceAuthorityStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "space_authority",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    PolicyJson = table.Column<string>(type: "TEXT", nullable: false),
                    Rev = table.Column<string>(type: "TEXT", nullable: true),
                    Deleted = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_authority", x => x.Space);
                });

            migrationBuilder.CreateTable(
                name: "space_member",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Did = table.Column<string>(type: "TEXT", nullable: false),
                    Read = table.Column<bool>(type: "INTEGER", nullable: false),
                    Write = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_member", x => new { x.Space, x.Did });
                });

            migrationBuilder.CreateTable(
                name: "space_registration",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Endpoint = table.Column<string>(type: "TEXT", nullable: false),
                    Token = table.Column<string>(type: "TEXT", nullable: false),
                    Expires = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_registration", x => new { x.Space, x.Endpoint, x.Token });
                });

            migrationBuilder.CreateTable(
                name: "space_writer",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Did = table.Column<string>(type: "TEXT", nullable: false),
                    SpaceRev = table.Column<string>(type: "TEXT", nullable: false),
                    RepoRev = table.Column<string>(type: "TEXT", nullable: true),
                    Digest = table.Column<byte[]>(type: "BLOB", nullable: true),
                    Removed = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_writer", x => new { x.Space, x.Did });
                });

            migrationBuilder.CreateIndex(
                name: "IX_space_writer_Space_SpaceRev",
                table: "space_writer",
                columns: new[] { "Space", "SpaceRev" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "space_authority");

            migrationBuilder.DropTable(
                name: "space_member");

            migrationBuilder.DropTable(
                name: "space_registration");

            migrationBuilder.DropTable(
                name: "space_writer");
        }
    }
}
