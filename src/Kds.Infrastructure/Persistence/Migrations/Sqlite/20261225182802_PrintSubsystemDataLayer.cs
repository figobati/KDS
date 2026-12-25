using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kds.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class PrintSubsystemDataLayer : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PrintTemplate_Kind",
                table: "PrintTemplate");

            migrationBuilder.DropColumn(
                name: "Lang",
                table: "PrintTemplate");

            migrationBuilder.RenameColumn(
                name: "BodyHtml",
                table: "PrintTemplate",
                newName: "BodyJson");

            migrationBuilder.AddColumn<string>(
                name: "DualLayout",
                table: "PrintTemplate",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "SecondLine");

            migrationBuilder.AddColumn<string>(
                name: "FontBindingsJson",
                table: "PrintTemplate",
                type: "TEXT",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<string>(
                name: "LangMode",
                table: "PrintTemplate",
                type: "TEXT",
                maxLength: 8,
                nullable: false,
                defaultValue: "Single");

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

            migrationBuilder.AddColumn<int>(
                name: "ElapsedMs",
                table: "PrintJob",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ErrorCode",
                table: "PrintJob",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ItemNameSnapshot",
                table: "PrintJob",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LastPrinterId",
                table: "PrintJob",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RenderModeSource",
                table: "PrintJob",
                type: "TEXT",
                maxLength: 24,
                nullable: false,
                defaultValue: "Printer");

            migrationBuilder.AddColumn<Guid>(
                name: "SourceJobId",
                table: "PrintJob",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TableCodeSnapshot",
                table: "PrintJob",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TableId",
                table: "PrintJob",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "FallbackPrinterId",
                table: "PrinterConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "QueueClearedAt",
                table: "PrinterConfig",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrintTemplate_Kind",
                table: "PrintTemplate",
                columns: new[] { "StoreId", "TemplateKind" });

            migrationBuilder.CreateIndex(
                name: "UX_PrintTemplate_Default",
                table: "PrintTemplate",
                columns: new[] { "StoreId", "TemplateKind" },
                unique: true,
                filter: "IsDefault = 1 AND IsDeleted = 0");

            migrationBuilder.CreateIndex(
                name: "IX_PrintJob_Source",
                table: "PrintJob",
                column: "SourceJobId");

            migrationBuilder.CreateIndex(
                name: "IX_PrintJob_Status",
                table: "PrintJob",
                columns: new[] { "Status", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PrintTemplate_Kind",
                table: "PrintTemplate");

            migrationBuilder.DropIndex(
                name: "UX_PrintTemplate_Default",
                table: "PrintTemplate");

            migrationBuilder.DropIndex(
                name: "IX_PrintJob_Source",
                table: "PrintJob");

            migrationBuilder.DropIndex(
                name: "IX_PrintJob_Status",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "DualLayout",
                table: "PrintTemplate");

            migrationBuilder.DropColumn(
                name: "FontBindingsJson",
                table: "PrintTemplate");

            migrationBuilder.DropColumn(
                name: "LangMode",
                table: "PrintTemplate");

            migrationBuilder.DropColumn(
                name: "PrimaryLang",
                table: "PrintTemplate");

            migrationBuilder.DropColumn(
                name: "SecondaryLang",
                table: "PrintTemplate");

            migrationBuilder.DropColumn(
                name: "ElapsedMs",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "ErrorCode",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "ItemNameSnapshot",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "LastPrinterId",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "RenderModeSource",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "SourceJobId",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "TableCodeSnapshot",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "TableId",
                table: "PrintJob");

            migrationBuilder.DropColumn(
                name: "FallbackPrinterId",
                table: "PrinterConfig");

            migrationBuilder.DropColumn(
                name: "QueueClearedAt",
                table: "PrinterConfig");

            migrationBuilder.RenameColumn(
                name: "BodyJson",
                table: "PrintTemplate",
                newName: "BodyHtml");

            migrationBuilder.AddColumn<string>(
                name: "Lang",
                table: "PrintTemplate",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "zh-CN");

            migrationBuilder.CreateIndex(
                name: "IX_PrintTemplate_Kind",
                table: "PrintTemplate",
                columns: new[] { "StoreId", "TemplateKind", "Lang" });
        }
    }
}
