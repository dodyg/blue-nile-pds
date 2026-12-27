using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccountManager.Migrations
{
    /// <inheritdoc />
    public partial class OAuthSessions : Migration
    {
        // RestoreSecurityTables was meant to create these, but Entity Framework never ran it: it has no Migration attribute.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "authorization_request",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Did = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    Parameters = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ClientId = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    ClientKey = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    DpopKey = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    MemberDid = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    MemberTicket = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    CodeHash = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    CodeExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    TokenId = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true)
                },
                constraints: table => table.PrimaryKey("PK_authorization_request", x => x.Id));

            migrationBuilder.CreateIndex(
                name: "IX_authorization_request_CodeHash",
                table: "authorization_request",
                column: "CodeHash");

            migrationBuilder.CreateTable(
                name: "token",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Did = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ClientId = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    ClientKey = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    DpopKey = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    MemberDid = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    Scope = table.Column<string>(type: "TEXT", nullable: false),
                    Permissions = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table => table.PrimaryKey("PK_token", x => x.Id));

            migrationBuilder.CreateIndex(
                name: "IX_token_Did",
                table: "token",
                column: "Did");

            migrationBuilder.CreateIndex(
                name: "IX_token_TokenHash",
                table: "token",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateTable(
                name: "used_refresh_token",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Did = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    UsedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    TokenId = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false)
                },
                constraints: table => table.PrimaryKey("PK_used_refresh_token", x => x.Id));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "authorization_request");
            migrationBuilder.DropTable(name: "token");
            migrationBuilder.DropTable(name: "used_refresh_token");
        }
    }
}
