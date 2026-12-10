using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MesApp.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class ManufacturingOrderFeed : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CanceledAt",
                table: "ManufacturingOrders",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ChangeStamp",
                table: "ManufacturingOrders",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CompletedAt",
                table: "ManufacturingOrders",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReleasedAt",
                table: "ManufacturingOrders",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ManufacturingOrders_ChangeStamp_Id",
                table: "ManufacturingOrders",
                columns: new[] { "ChangeStamp", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ManufacturingOrders_ChangeStamp_Id",
                table: "ManufacturingOrders");

            migrationBuilder.DropColumn(
                name: "CanceledAt",
                table: "ManufacturingOrders");

            migrationBuilder.DropColumn(
                name: "ChangeStamp",
                table: "ManufacturingOrders");

            migrationBuilder.DropColumn(
                name: "CompletedAt",
                table: "ManufacturingOrders");

            migrationBuilder.DropColumn(
                name: "ReleasedAt",
                table: "ManufacturingOrders");
        }
    }
}
