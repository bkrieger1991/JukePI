using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JoniBox.Cloud.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDeviceProvisioningTokens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DeviceProvisioningTokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HouseholdId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    DeviceName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    InstallPiper = table.Column<bool>(type: "boolean", nullable: false),
                    AutoReboot = table.Column<bool>(type: "boolean", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeviceProvisioningTokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeviceProvisioningTokens_Devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "Devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_DeviceProvisioningTokens_Households_HouseholdId",
                        column: x => x.HouseholdId,
                        principalTable: "Households",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DeviceProvisioningTokens_Users_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DeviceProvisioningTokens_CreatedByUserId",
                table: "DeviceProvisioningTokens",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceProvisioningTokens_DeviceId",
                table: "DeviceProvisioningTokens",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceProvisioningTokens_ExpiresAt",
                table: "DeviceProvisioningTokens",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceProvisioningTokens_HouseholdId",
                table: "DeviceProvisioningTokens",
                column: "HouseholdId");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceProvisioningTokens_TokenHash",
                table: "DeviceProvisioningTokens",
                column: "TokenHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeviceProvisioningTokens");
        }
    }
}
