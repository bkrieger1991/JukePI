using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JoniBox.Cloud.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDeviceInstalledBundleSha256 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InstalledBundleSha256",
                table: "Devices",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InstalledBundleSha256",
                table: "Devices");
        }
    }
}
