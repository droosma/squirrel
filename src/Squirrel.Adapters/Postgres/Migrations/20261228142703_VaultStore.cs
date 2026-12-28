using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class VaultStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "onedrive_connections",
                columns: table => new
                {
                    owner_provider = table.Column<string>(type: "text", nullable: false),
                    owner_user_id = table.Column<string>(type: "text", nullable: false),
                    account_id = table.Column<string>(type: "text", nullable: false),
                    account_name = table.Column<string>(type: "text", nullable: false),
                    token = table.Column<byte[]>(type: "bytea", nullable: false),
                    saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    trouble = table.Column<string>(type: "text", nullable: true),
                    retry_after = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    folder = table.Column<string>(type: "text", nullable: true),
                    folder_item_id = table.Column<string>(type: "text", nullable: true),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    waiting = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_onedrive_connections", x => new { x.owner_provider, x.owner_user_id });
                });

            migrationBuilder.CreateTable(
                name: "vault_notes",
                columns: table => new
                {
                    owner_provider = table.Column<string>(type: "text", nullable: false),
                    owner_user_id = table.Column<string>(type: "text", nullable: false),
                    account_id = table.Column<string>(type: "text", nullable: false),
                    node_type = table.Column<string>(type: "text", nullable: false),
                    node_id = table.Column<string>(type: "text", nullable: false),
                    folder = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    name_key = table.Column<string>(type: "text", nullable: false),
                    item_id = table.Column<string>(type: "text", nullable: true),
                    etag = table.Column<string>(type: "text", nullable: true),
                    format = table.Column<int>(type: "integer", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    own_hash = table.Column<string>(type: "text", nullable: true),
                    content_hash = table.Column<string>(type: "text", nullable: true),
                    written_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sending_hash = table.Column<string>(type: "text", nullable: true),
                    sending_content_hash = table.Column<string>(type: "text", nullable: true),
                    looked_since_gone = table.Column<bool>(type: "boolean", nullable: false),
                    not_there = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vault_notes", x => new { x.owner_provider, x.owner_user_id, x.account_id, x.node_type, x.node_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_vault_notes_owner_provider_owner_user_id_account_id_name_key",
                table: "vault_notes",
                columns: new[] { "owner_provider", "owner_user_id", "account_id", "name_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "onedrive_connections");

            migrationBuilder.DropTable(
                name: "vault_notes");
        }
    }
}
