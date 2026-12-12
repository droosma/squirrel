using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class DigestRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "built_from_item_count",
                table: "topics",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "digest_last_item_id",
                table: "topics",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "digest_version",
                table: "topics",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "digest_runs",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    topics_updated = table.Column<int>(type: "integer", nullable: false),
                    items_folded = table.Column<int>(type: "integer", nullable: false),
                    skipped = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_digest_runs", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_digest_runs_provider_user_id",
                table: "digest_runs",
                columns: new[] { "provider", "user_id" },
                unique: true,
                filter: "status IN ('requested', 'running')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "digest_runs");

            migrationBuilder.DropColumn(
                name: "built_from_item_count",
                table: "topics");

            migrationBuilder.DropColumn(
                name: "digest_last_item_id",
                table: "topics");

            migrationBuilder.DropColumn(
                name: "digest_version",
                table: "topics");
        }
    }
}
