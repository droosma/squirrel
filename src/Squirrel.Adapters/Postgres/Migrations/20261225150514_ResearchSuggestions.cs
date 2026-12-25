using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class ResearchSuggestions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "changes",
                table: "researches",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_look_at",
                table: "researches",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "web",
                table: "researches",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "state",
                table: "research_questions",
                type: "text",
                nullable: false,
                defaultValue: "open");

            migrationBuilder.CreateTable(
                name: "research_looks",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    owner_provider = table.Column<string>(type: "text", nullable: false),
                    owner_user_id = table.Column<string>(type: "text", nullable: false),
                    looked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_research_looks", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "research_suggestions",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    research_id = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    url = table.Column<string>(type: "text", nullable: false),
                    place = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    found_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    item_id = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_research_suggestions", x => x.id);
                    table.ForeignKey(
                        name: "fk_research_suggestions_researches_research_id",
                        column: x => x.research_id,
                        principalTable: "researches",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_research_looks_owner_provider_owner_user_id_looked_at",
                table: "research_looks",
                columns: new[] { "owner_provider", "owner_user_id", "looked_at" });

            migrationBuilder.CreateIndex(
                name: "ix_research_suggestions_research_id_url",
                table: "research_suggestions",
                columns: new[] { "research_id", "url" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "research_looks");

            migrationBuilder.DropTable(
                name: "research_suggestions");

            migrationBuilder.DropColumn(
                name: "changes",
                table: "researches");

            migrationBuilder.DropColumn(
                name: "next_look_at",
                table: "researches");

            migrationBuilder.DropColumn(
                name: "web",
                table: "researches");

            migrationBuilder.DropColumn(
                name: "state",
                table: "research_questions");
        }
    }
}
