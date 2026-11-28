using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JoniBox.Cloud.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDeviceReportedLibraryJson : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReportedLibraryJson",
                table: "Devices",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReportedLibraryJson",
                table: "Devices");
        }
    }
}
