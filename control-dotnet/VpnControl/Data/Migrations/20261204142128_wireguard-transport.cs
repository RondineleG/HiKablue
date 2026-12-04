using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VpnControl.Data.Migrations
{
    /// <inheritdoc />
    public partial class WireGuardTransport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "transport",
                table: "sessions",
                type: "text",
                nullable: false,
                defaultValue: "lab");

            migrationBuilder.AddColumn<string>(
                name: "wireguard_endpoint",
                table: "nodes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "wireguard_public_key",
                table: "nodes",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "transport",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "wireguard_endpoint",
                table: "nodes");

            migrationBuilder.DropColumn(
                name: "wireguard_public_key",
                table: "nodes");
        }
    }
}
