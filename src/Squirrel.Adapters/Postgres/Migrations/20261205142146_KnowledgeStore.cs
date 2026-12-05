using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class KnowledgeStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "entities",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    name_key = table.Column<string>(type: "text", nullable: false),
                    merged_into = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_entities", x => x.id);
                    table.ForeignKey(
                        name: "fk_entities_entities_merged_into",
                        column: x => x.merged_into,
                        principalTable: "entities",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "links",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    provider = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    from_type = table.Column<string>(type: "text", nullable: false),
                    from_id = table.Column<string>(type: "text", nullable: false),
                    to_type = table.Column<string>(type: "text", nullable: false),
                    to_id = table.Column<string>(type: "text", nullable: false),
                    origin = table.Column<string>(type: "text", nullable: false),
                    source_item_id = table.Column<string>(type: "text", nullable: true),
                    confidence = table.Column<double>(type: "double precision", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_links", x => x.id);
                    table.ForeignKey(
                        name: "fk_links_captures_source_item_id",
                        column: x => x.source_item_id,
                        principalTable: "captures",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "topics",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    name_key = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    digest = table.Column<string>(type: "text", nullable: true),
                    tag = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_topics", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "claims",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    item_id = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    quote = table.Column<string>(type: "text", nullable: true),
                    subject_entity_id = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_claims", x => x.id);
                    table.ForeignKey(
                        name: "fk_claims_captures_item_id",
                        column: x => x.item_id,
                        principalTable: "captures",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_claims_entities_subject_entity_id",
                        column: x => x.subject_entity_id,
                        principalTable: "entities",
                        principalColumn: "id");
                });

            migrationBuilder.CreateTable(
                name: "entity_aliases",
                columns: table => new
                {
                    entity_id = table.Column<string>(type: "text", nullable: false),
                    alias_key = table.Column<string>(type: "text", nullable: false),
                    alias = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_entity_aliases", x => new { x.entity_id, x.alias_key });
                    table.ForeignKey(
                        name: "fk_entity_aliases_entities_entity_id",
                        column: x => x.entity_id,
                        principalTable: "entities",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_claims_item_id",
                table: "claims",
                column: "item_id");

            migrationBuilder.CreateIndex(
                name: "ix_claims_provider_user_id_item_id",
                table: "claims",
                columns: new[] { "provider", "user_id", "item_id" });

            migrationBuilder.CreateIndex(
                name: "ix_claims_subject_entity_id",
                table: "claims",
                column: "subject_entity_id");

            migrationBuilder.CreateIndex(
                name: "ix_entities_merged_into",
                table: "entities",
                column: "merged_into");

            migrationBuilder.CreateIndex(
                name: "ix_entities_provider_user_id_name_key",
                table: "entities",
                columns: new[] { "provider", "user_id", "name_key" })
                .Annotation("Npgsql:IndexOperators", new[] { "text_ops", "text_ops", "text_pattern_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_entities_provider_user_id_type_name_key",
                table: "entities",
                columns: new[] { "provider", "user_id", "type", "name_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_entity_aliases_alias_key",
                table: "entity_aliases",
                column: "alias_key")
                .Annotation("Npgsql:IndexOperators", new[] { "text_pattern_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_links_provider_user_id_from_type_from_id",
                table: "links",
                columns: new[] { "provider", "user_id", "from_type", "from_id" });

            migrationBuilder.CreateIndex(
                name: "ix_links_provider_user_id_kind_from_id_to_id",
                table: "links",
                columns: new[] { "provider", "user_id", "kind", "from_id", "to_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_links_provider_user_id_to_type_to_id",
                table: "links",
                columns: new[] { "provider", "user_id", "to_type", "to_id" });

            migrationBuilder.CreateIndex(
                name: "ix_links_source_item_id",
                table: "links",
                column: "source_item_id");

            migrationBuilder.CreateIndex(
                name: "ix_topics_provider_user_id_name_key",
                table: "topics",
                columns: new[] { "provider", "user_id", "name_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_topics_provider_user_id_state",
                table: "topics",
                columns: new[] { "provider", "user_id", "state" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "claims");

            migrationBuilder.DropTable(
                name: "entity_aliases");

            migrationBuilder.DropTable(
                name: "links");

            migrationBuilder.DropTable(
                name: "topics");

            migrationBuilder.DropTable(
                name: "entities");
        }
    }
}
