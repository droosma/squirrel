using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class HeartbeatMediaState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "media_reason",
                table: "worker_heartbeats",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "media_state",
                table: "worker_heartbeats",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "media_reason",
                table: "worker_heartbeats");

            migrationBuilder.DropColumn(
                name: "media_state",
                table: "worker_heartbeats");
        }
    }
}
