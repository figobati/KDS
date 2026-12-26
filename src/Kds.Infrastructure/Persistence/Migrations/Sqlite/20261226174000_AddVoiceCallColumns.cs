using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kds.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddVoiceCallColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PreviousBody",
                table: "VoiceTemplate",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PreviousIsEnabled",
                table: "VoiceTemplate",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SkipReason",
                table: "CallLog",
                type: "TEXT",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PreviousBody",
                table: "VoiceTemplate");

            migrationBuilder.DropColumn(
                name: "PreviousIsEnabled",
                table: "VoiceTemplate");

            migrationBuilder.DropColumn(
                name: "SkipReason",
                table: "CallLog");
        }
    }
}
