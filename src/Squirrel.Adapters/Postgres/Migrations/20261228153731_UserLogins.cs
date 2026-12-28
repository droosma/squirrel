using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class UserLogins : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "user_logins",
                columns: table => new
                {
                    provider = table.Column<string>(type: "text", nullable: false),
                    login_id = table.Column<string>(type: "text", nullable: false),
                    user_provider = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: true),
                    added_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    removed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sessions_ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_logins", x => new { x.provider, x.login_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_user_logins_user_provider_user_id_provider",
                table: "user_logins",
                columns: new[] { "user_provider", "user_id", "provider" },
                unique: true,
                filter: "removed_at IS NULL");

            // Each user gets its first login. A user that a previous release makes later has none: the store answers as if it has.
            migrationBuilder.Sql("""
                INSERT INTO user_logins (provider, login_id, user_provider, user_id, name, added_at)
                SELECT provider, user_id, provider, user_id, login, created_at FROM users
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "user_logins");
        }
    }
}
