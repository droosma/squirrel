using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class StepHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "capture_steps",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    item_id = table.Column<string>(type: "text", nullable: false),
                    run_id = table.Column<string>(type: "text", nullable: true),
                    step = table.Column<string>(type: "text", nullable: false),
                    handler = table.Column<string>(type: "text", nullable: false),
                    version = table.Column<string>(type: "text", nullable: false),
                    config_hash = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    result = table.Column<string>(type: "json", nullable: true),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_capture_steps", x => x.id);
                    table.ForeignKey(
                        name: "fk_capture_steps_captures_item_id",
                        column: x => x.item_id,
                        principalTable: "captures",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_capture_steps_item_id_id",
                table: "capture_steps",
                columns: new[] { "item_id", "id" });

            // Expand release (CLAUDE.md): copy the existing step results (jsonb) into the history, in their stored order.
            // Run id and config hash did not exist before; they stay null. The jsonb column stays and is still written.
            migrationBuilder.Sql("""
                INSERT INTO capture_steps (item_id, run_id, step, handler, version, config_hash, status, started_at, finished_at, result, error)
                SELECT c.id, NULL, e.value->>'step', e.value->>'handler', e.value->>'version', NULL, e.value->>'status',
                       (e.value->>'startedAt')::timestamptz, (e.value->>'finishedAt')::timestamptz,
                       CASE WHEN jsonb_typeof(e.value->'result') = 'object' THEN (e.value->'result')::json END, e.value->>'error'
                FROM captures c CROSS JOIN LATERAL jsonb_array_elements(c.steps) WITH ORDINALITY AS e(value, position)
                ORDER BY c.id, e.position;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "capture_steps");
        }
    }
}
