using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class VaultNoteSearched : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "searched",
                table: "vault_notes",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "searched",
                table: "vault_notes");
        }
    }
}
