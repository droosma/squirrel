using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class StopMappingSteps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Empty on purpose: captures.steps stays (with its default) for a rollback to v0.12.1; the drop is #23 step 4b, one release later.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Empty on purpose: see Up.
        }
    }
}
