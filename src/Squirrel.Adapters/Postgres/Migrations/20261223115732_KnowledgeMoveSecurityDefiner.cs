using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <summary>
    /// The move of #560 creates temp tables, and the services' role has no TEMP right on an installed server (INST-2, #570). The function now runs
    /// with the rights of its owner, the migration role, with a fixed search_path that ends in pg_temp. No new grant, no table change; the previous
    /// release runs on the result.
    /// </summary>
    public partial class KnowledgeMoveSecurityDefiner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER FUNCTION squirrel_move_knowledge_to_item_owners() SECURITY DEFINER SET search_path = public, pg_temp;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER FUNCTION squirrel_move_knowledge_to_item_owners() SECURITY INVOKER RESET search_path;");
        }
    }
}
