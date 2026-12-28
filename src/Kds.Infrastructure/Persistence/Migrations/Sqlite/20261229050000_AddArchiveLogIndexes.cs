using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kds.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddArchiveLogIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_EventLog_Time",
                table: "EventLog",
                column: "ReceivedAt");

            migrationBuilder.CreateIndex(
                name: "IX_OperationLog_Biz_Action",
                table: "OperationLog",
                columns: new[] { "BusinessDate", "Action" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EventLog_Time",
                table: "EventLog");

            migrationBuilder.DropIndex(
                name: "IX_OperationLog_Biz_Action",
                table: "OperationLog");
        }
    }
}
