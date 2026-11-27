using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JoniBox.Cloud.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class RenameAuth0SubToOidcSub : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "Auth0Sub",
                table: "Users",
                newName: "OidcSub");

            migrationBuilder.RenameIndex(
                name: "IX_Users_Auth0Sub",
                table: "Users",
                newName: "IX_Users_OidcSub");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "OidcSub",
                table: "Users",
                newName: "Auth0Sub");

            migrationBuilder.RenameIndex(
                name: "IX_Users_OidcSub",
                table: "Users",
                newName: "IX_Users_Auth0Sub");
        }
    }
}
