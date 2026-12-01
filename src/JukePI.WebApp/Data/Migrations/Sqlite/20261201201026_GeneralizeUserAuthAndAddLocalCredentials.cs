using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JukePI.WebApp.Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class GeneralizeUserAuthAndAddLocalCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Users_OidcSub",
                table: "Users");

            migrationBuilder.RenameColumn(
                name: "OidcSub",
                table: "Users",
                newName: "AuthSubject");

            migrationBuilder.AddColumn<string>(
                name: "AuthProvider",
                table: "Users",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "oidc");

            migrationBuilder.AddColumn<bool>(
                name: "IsAdmin",
                table: "Users",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "LocalCredentials",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    NormalizedUsername = table.Column<string>(type: "TEXT", maxLength: 320, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    FailedLoginAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    LockoutEnd = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LocalCredentials", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_LocalCredentials_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Users_AuthProvider_AuthSubject",
                table: "Users",
                columns: new[] { "AuthProvider", "AuthSubject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LocalCredentials_NormalizedUsername",
                table: "LocalCredentials",
                column: "NormalizedUsername",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LocalCredentials");

            migrationBuilder.DropIndex(
                name: "IX_Users_AuthProvider_AuthSubject",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "AuthProvider",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "IsAdmin",
                table: "Users");

            migrationBuilder.RenameColumn(
                name: "AuthSubject",
                table: "Users",
                newName: "OidcSub");

            migrationBuilder.CreateIndex(
                name: "IX_Users_OidcSub",
                table: "Users",
                column: "OidcSub",
                unique: true);
        }
    }
}
