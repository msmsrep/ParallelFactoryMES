using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MesApp.Migrations.PostgreSql.Migrations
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
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_InventoryAdjustmentRequests_PendingLotId_LocationId",
                table: "InventoryAdjustmentRequests",
                columns: new[] { "PendingLotId", "LocationId" },
                unique: true);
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
