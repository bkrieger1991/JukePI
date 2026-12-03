using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JukePI.WebApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAlbumSpotifyUri : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SpotifyUri",
                table: "Albums",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SpotifyUri",
                table: "Albums");
        }
    }
}
