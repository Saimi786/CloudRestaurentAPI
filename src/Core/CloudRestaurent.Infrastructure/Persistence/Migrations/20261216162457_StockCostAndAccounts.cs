using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CloudRestaurent.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StockCostAndAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CashRegisterShiftId",
                table: "Payments",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "CostAmount",
                table: "OrderLines",
                type: "decimal(18,4)",
                precision: 18,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "IngredientProductId",
                table: "OrderLineModifiers",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "IngredientQuantity",
                table: "OrderLineModifiers",
                type: "decimal(18,6)",
                precision: 18,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "IngredientUnitId",
                table: "OrderLineModifiers",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "IngredientProductId",
                table: "Modifiers",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "IngredientQuantity",
                table: "Modifiers",
                type: "decimal(18,6)",
                precision: 18,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "IngredientUnitId",
                table: "Modifiers",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Payments_CashRegisterShiftId",
                table: "Payments",
                column: "CashRegisterShiftId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Payments_CashRegisterShiftId",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "CashRegisterShiftId",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "CostAmount",
                table: "OrderLines");

            migrationBuilder.DropColumn(
                name: "IngredientProductId",
                table: "OrderLineModifiers");

            migrationBuilder.DropColumn(
                name: "IngredientQuantity",
                table: "OrderLineModifiers");

            migrationBuilder.DropColumn(
                name: "IngredientUnitId",
                table: "OrderLineModifiers");

            migrationBuilder.DropColumn(
                name: "IngredientProductId",
                table: "Modifiers");

            migrationBuilder.DropColumn(
                name: "IngredientQuantity",
                table: "Modifiers");

            migrationBuilder.DropColumn(
                name: "IngredientUnitId",
                table: "Modifiers");
        }
    }
}
