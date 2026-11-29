using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class QueueLanes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "queue_jobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "lane",
                table: "queue_jobs",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "kind",
                table: "queue_jobs");

            migrationBuilder.DropColumn(
                name: "lane",
                table: "queue_jobs");
        }
    }
}
