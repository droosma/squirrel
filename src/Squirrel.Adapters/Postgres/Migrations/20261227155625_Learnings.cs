using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class Learnings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "learnings",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    owner_provider = table.Column<string>(type: "text", nullable: false),
                    owner_user_id = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    why = table.Column<string>(type: "text", nullable: false),
                    how = table.Column<string>(type: "text", nullable: true),
                    text_item_id = table.Column<string>(type: "text", nullable: false),
                    done_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_learnings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "learning_pairs",
                columns: table => new
                {
                    a_id = table.Column<string>(type: "text", nullable: false),
                    b_id = table.Column<string>(type: "text", nullable: false),
                    owner_provider = table.Column<string>(type: "text", nullable: false),
                    owner_user_id = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    reason_item_id = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_learning_pairs", x => new { x.a_id, x.b_id });
                    table.ForeignKey(
                        name: "fk_learning_pairs_learnings_a_id",
                        column: x => x.a_id,
                        principalTable: "learnings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_learning_pairs_learnings_b_id",
                        column: x => x.b_id,
                        principalTable: "learnings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "learning_sources",
                columns: table => new
                {
                    learning_id = table.Column<string>(type: "text", nullable: false),
                    item_id = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    why = table.Column<string>(type: "text", nullable: false),
                    how = table.Column<string>(type: "text", nullable: true),
                    quote = table.Column<string>(type: "text", nullable: true),
                    position = table.Column<int>(type: "integer", nullable: false),
                    added_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_learning_sources", x => new { x.learning_id, x.item_id });
                    table.ForeignKey(
                        name: "fk_learning_sources_captures_item_id",
                        column: x => x.item_id,
                        principalTable: "captures",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_learning_sources_learnings_learning_id",
                        column: x => x.learning_id,
                        principalTable: "learnings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_learning_pairs_b_id",
                table: "learning_pairs",
                column: "b_id");

            migrationBuilder.CreateIndex(
                name: "ix_learning_pairs_owner_provider_owner_user_id",
                table: "learning_pairs",
                columns: new[] { "owner_provider", "owner_user_id" });

            migrationBuilder.CreateIndex(
                name: "ix_learning_pairs_reason_item_id",
                table: "learning_pairs",
                column: "reason_item_id");

            migrationBuilder.CreateIndex(
                name: "ix_learning_sources_item_id",
                table: "learning_sources",
                column: "item_id");

            migrationBuilder.CreateIndex(
                name: "ix_learnings_owner_provider_owner_user_id",
                table: "learnings",
                columns: new[] { "owner_provider", "owner_user_id" });

            migrationBuilder.Sql("""
                ALTER TABLE learnings ADD COLUMN search tsvector GENERATED ALWAYS AS (
                    to_tsvector('simple', regexp_replace(text || ' ' || why || ' ' || coalesce(how, ''), '[^[:alnum:]]+', ' ', 'g'))
                ) STORED
                """);
            migrationBuilder.Sql("CREATE INDEX ix_learnings_search ON learnings USING gin (search)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "learning_pairs");

            migrationBuilder.DropTable(
                name: "learning_sources");

            migrationBuilder.DropTable(
                name: "learnings");
        }
    }
}
