using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class Research : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "researches",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    owner_provider = table.Column<string>(type: "text", nullable: false),
                    owner_user_id = table.Column<string>(type: "text", nullable: false),
                    topic_id = table.Column<string>(type: "text", nullable: false),
                    question = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    stopped = table.Column<bool>(type: "boolean", nullable: false),
                    answer = table.Column<string>(type: "text", nullable: true),
                    citations = table.Column<string>(type: "jsonb", nullable: false),
                    run_queued = table.Column<bool>(type: "boolean", nullable: false),
                    run_again = table.Column<bool>(type: "boolean", nullable: false),
                    run = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_researches", x => x.id);
                    table.ForeignKey(
                        name: "fk_researches_topics_topic_id",
                        column: x => x.topic_id,
                        principalTable: "topics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "research_findings",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    research_id = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    citations = table.Column<string>(type: "jsonb", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    origin = table.Column<string>(type: "text", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_research_findings", x => x.id);
                    table.ForeignKey(
                        name: "fk_research_findings_researches_research_id",
                        column: x => x.research_id,
                        principalTable: "researches",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "research_messages",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    research_id = table.Column<string>(type: "text", nullable: false),
                    question = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    answer = table.Column<string>(type: "text", nullable: true),
                    citations = table.Column<string>(type: "jsonb", nullable: false),
                    answered = table.Column<bool>(type: "boolean", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: true),
                    kept_finding_id = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_research_messages", x => x.id);
                    table.ForeignKey(
                        name: "fk_research_messages_researches_research_id",
                        column: x => x.research_id,
                        principalTable: "researches",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "research_questions",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    research_id = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    origin = table.Column<string>(type: "text", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_research_questions", x => x.id);
                    table.ForeignKey(
                        name: "fk_research_questions_researches_research_id",
                        column: x => x.research_id,
                        principalTable: "researches",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_research_findings_research_id",
                table: "research_findings",
                column: "research_id");

            migrationBuilder.CreateIndex(
                name: "ix_research_messages_research_id_created_at",
                table: "research_messages",
                columns: new[] { "research_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_research_questions_research_id",
                table: "research_questions",
                column: "research_id");

            migrationBuilder.CreateIndex(
                name: "ix_researches_owner_provider_owner_user_id_created_at",
                table: "researches",
                columns: new[] { "owner_provider", "owner_user_id", "created_at" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_researches_topic_id",
                table: "researches",
                column: "topic_id",
                unique: true,
                filter: "NOT stopped");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "research_findings");

            migrationBuilder.DropTable(
                name: "research_messages");

            migrationBuilder.DropTable(
                name: "research_questions");

            migrationBuilder.DropTable(
                name: "researches");
        }
    }
}
