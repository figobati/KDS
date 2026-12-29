using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kds.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddVoicePlaybackColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "VoiceOutput",
                table: "StoreConfig",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "Screen");

            migrationBuilder.AddColumn<Guid>(
                name: "VoiceTerminalId",
                table: "StoreConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PlayTerminalId",
                table: "CallLog",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VoiceOutput",
                table: "StoreConfig");

            migrationBuilder.DropColumn(
                name: "VoiceTerminalId",
                table: "StoreConfig");

            migrationBuilder.DropColumn(
                name: "PlayTerminalId",
                table: "CallLog");
        }
    }
}
