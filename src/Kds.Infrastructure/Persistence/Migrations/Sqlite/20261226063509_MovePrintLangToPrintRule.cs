using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kds.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class MovePrintLangToPrintRule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PrimaryLang",
                table: "PrintTemplate");

            migrationBuilder.DropColumn(
                name: "SecondaryLang",
                table: "PrintTemplate");

            migrationBuilder.AddColumn<string>(
                name: "PrimaryLang",
                table: "PrintRule",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SecondaryLang",
                table: "PrintRule",
                type: "TEXT",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PrimaryLang",
                table: "PrintRule");

            migrationBuilder.DropColumn(
                name: "SecondaryLang",
                table: "PrintRule");

            migrationBuilder.AddColumn<string>(
                name: "PrimaryLang",
                table: "PrintTemplate",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SecondaryLang",
                table: "PrintTemplate",
                type: "TEXT",
                maxLength: 16,
                nullable: true);
        }
    }
}
