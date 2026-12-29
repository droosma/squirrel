using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Squirrel.Adapters.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class VaultProgress : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "folder_url",
                table: "onedrive_connections",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "progress_at",
                table: "onedrive_connections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "progress_current",
                table: "onedrive_connections",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "progress_done",
                table: "onedrive_connections",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "progress_total",
                table: "onedrive_connections",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "folder_url",
                table: "onedrive_connections");

            migrationBuilder.DropColumn(
                name: "progress_at",
                table: "onedrive_connections");

            migrationBuilder.DropColumn(
                name: "progress_current",
                table: "onedrive_connections");

            migrationBuilder.DropColumn(
                name: "progress_done",
                table: "onedrive_connections");

            migrationBuilder.DropColumn(
                name: "progress_total",
                table: "onedrive_connections");
        }
    }
}
