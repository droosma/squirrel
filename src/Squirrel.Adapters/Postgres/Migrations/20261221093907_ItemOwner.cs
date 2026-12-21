using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class ItemOwner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "owner_provider",
                table: "captures",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "owner_user_id",
                table: "captures",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_captures_owner_provider_owner_user_id_captured_at",
                table: "captures",
                columns: new[] { "owner_provider", "owner_user_id", "captured_at" },
                descending: new[] { false, false, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_captures_owner_provider_owner_user_id_captured_at",
                table: "captures");

            migrationBuilder.DropColumn(
                name: "owner_provider",
                table: "captures");

            migrationBuilder.DropColumn(
                name: "owner_user_id",
                table: "captures");
        }
    }
}
