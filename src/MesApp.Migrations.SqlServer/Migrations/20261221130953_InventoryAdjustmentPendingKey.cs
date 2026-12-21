using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MesApp.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class InventoryAdjustmentPendingKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PendingLotId",
                table: "InventoryAdjustmentRequests",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_InventoryAdjustmentRequests_PendingLotId_LocationId",
                table: "InventoryAdjustmentRequests",
                columns: new[] { "PendingLotId", "LocationId" },
                unique: true,
                filter: "[PendingLotId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InventoryAdjustmentRequests_PendingLotId_LocationId",
                table: "InventoryAdjustmentRequests");

            migrationBuilder.DropColumn(
                name: "PendingLotId",
                table: "InventoryAdjustmentRequests");
        }
    }
}
