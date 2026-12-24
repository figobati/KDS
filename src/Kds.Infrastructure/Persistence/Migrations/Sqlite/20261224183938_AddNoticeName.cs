using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kds.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddNoticeName : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NoticeAt",
                table: "OrderHeader",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NoticeName",
                table: "OrderHeader",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NoticeAt",
                table: "OrderDetail",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NoticeName",
                table: "OrderDetail",
                type: "TEXT",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NoticeAt",
                table: "OrderHeader");

            migrationBuilder.DropColumn(
                name: "NoticeName",
                table: "OrderHeader");

            migrationBuilder.DropColumn(
                name: "NoticeAt",
                table: "OrderDetail");

            migrationBuilder.DropColumn(
                name: "NoticeName",
                table: "OrderDetail");
        }
    }
}
