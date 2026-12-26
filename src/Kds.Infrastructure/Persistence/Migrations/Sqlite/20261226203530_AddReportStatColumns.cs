using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kds.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddReportStatColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CancelledAmountCount",
                table: "DailyStoreStat",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "DoneCount",
                table: "DailyStoreStat",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "VoidAmountCount",
                table: "DailyStoreStat",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "CancelledAmountCount",
                table: "DailyDimStat",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "DoneCount",
                table: "DailyDimStat",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "P50ElapsedSeconds",
                table: "DailyDimStat",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VoidAmountCount",
                table: "DailyDimStat",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CancelledAmountCount",
                table: "DailyStoreStat");

            migrationBuilder.DropColumn(
                name: "DoneCount",
                table: "DailyStoreStat");

            migrationBuilder.DropColumn(
                name: "VoidAmountCount",
                table: "DailyStoreStat");

            migrationBuilder.DropColumn(
                name: "CancelledAmountCount",
                table: "DailyDimStat");

            migrationBuilder.DropColumn(
                name: "DoneCount",
                table: "DailyDimStat");

            migrationBuilder.DropColumn(
                name: "P50ElapsedSeconds",
                table: "DailyDimStat");

            migrationBuilder.DropColumn(
                name: "VoidAmountCount",
                table: "DailyDimStat");
        }
    }
}
