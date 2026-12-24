using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueNilePds.Pds.ActorStore.Migrations
{
    /// <inheritdoc />
    public partial class SpaceWriterStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "space_record",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Collection = table.Column<string>(type: "TEXT", nullable: false),
                    Rkey = table.Column<string>(type: "TEXT", nullable: false),
                    Cid = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<byte[]>(type: "BLOB", nullable: false),
                    Rev = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_record", x => new { x.Space, x.Collection, x.Rkey });
                });

            migrationBuilder.CreateTable(
                name: "space_repo",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Rev = table.Column<string>(type: "TEXT", nullable: false),
                    HashState = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_repo", x => x.Space);
                });

            migrationBuilder.CreateTable(
                name: "space_repo_op",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Rev = table.Column<string>(type: "TEXT", nullable: false),
                    Index = table.Column<int>(type: "INTEGER", nullable: false),
                    Collection = table.Column<string>(type: "TEXT", nullable: false),
                    Rkey = table.Column<string>(type: "TEXT", nullable: false),
                    PreviousCid = table.Column<string>(type: "TEXT", nullable: true),
                    Cid = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_repo_op", x => new { x.Space, x.Rev, x.Index });
                });

            migrationBuilder.CreateTable(
                name: "space_writer_notification",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Rev = table.Column<string>(type: "TEXT", nullable: false),
                    Digest = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_writer_notification", x => new { x.Space, x.Rev });
                });

            migrationBuilder.CreateTable(
                name: "space_record_blob",
                columns: table => new
                {
                    Space = table.Column<string>(type: "TEXT", nullable: false),
                    Collection = table.Column<string>(type: "TEXT", nullable: false),
                    Rkey = table.Column<string>(type: "TEXT", nullable: false),
                    BlobCid = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_space_record_blob", x => new { x.Space, x.Collection, x.Rkey, x.BlobCid });
                    table.ForeignKey(
                        name: "FK_space_record_blob_space_record_Space_Collection_Rkey",
                        columns: x => new { x.Space, x.Collection, x.Rkey },
                        principalTable: "space_record",
                        principalColumns: new[] { "Space", "Collection", "Rkey" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_space_record_blob_BlobCid",
                table: "space_record_blob",
                column: "BlobCid");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "space_record_blob");

            migrationBuilder.DropTable(
                name: "space_repo");

            migrationBuilder.DropTable(
                name: "space_repo_op");

            migrationBuilder.DropTable(
                name: "space_writer_notification");

            migrationBuilder.DropTable(
                name: "space_record");
        }
    }
}
