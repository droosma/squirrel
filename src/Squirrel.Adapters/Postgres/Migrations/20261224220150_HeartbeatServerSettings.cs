using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class HeartbeatServerSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "claude_token_set",
                table: "worker_heartbeats",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "media_enabled_set",
                table: "worker_heartbeats",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "speech_endpoint_set",
                table: "worker_heartbeats",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "speech_key_set",
                table: "worker_heartbeats",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "claude_token_set",
                table: "worker_heartbeats");

            migrationBuilder.DropColumn(
                name: "media_enabled_set",
                table: "worker_heartbeats");

            migrationBuilder.DropColumn(
                name: "speech_endpoint_set",
                table: "worker_heartbeats");

            migrationBuilder.DropColumn(
                name: "speech_key_set",
                table: "worker_heartbeats");
        }
    }
}
