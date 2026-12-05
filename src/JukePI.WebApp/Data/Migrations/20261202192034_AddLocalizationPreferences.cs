using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JukePI.WebApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddLocalizationPreferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PreferredLanguage",
                table: "Users",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreferredTimeFormat",
                table: "Users",
                type: "character varying(8)",
                maxLength: 8,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DefaultLanguage",
                table: "Households",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "de");

            migrationBuilder.AddColumn<string>(
                name: "TimeFormat",
                table: "Households",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "24h");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PreferredLanguage",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "PreferredTimeFormat",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "DefaultLanguage",
                table: "Households");

            migrationBuilder.DropColumn(
                name: "TimeFormat",
                table: "Households");
        }
    }
}
