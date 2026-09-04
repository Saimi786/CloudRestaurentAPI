using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CloudRestaurent.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ProductPosFlagsAndPrinters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Default MergeItem = true so existing menu items keep the legacy
            // behaviour of incrementing qty on re-ring. New items inherit the
            // same default from the domain constructor.
            migrationBuilder.AddColumn<bool>(
                name: "MergeItem",
                table: "Products",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "PrintOnKot1",
                table: "Products",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "PrintOnKot2",
                table: "Products",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Kot1PrinterName",
                table: "BusinessSettings",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Kot2PrinterName",
                table: "BusinessSettings",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReceiptPrinterName",
                table: "BusinessSettings",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MergeItem",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "PrintOnKot1",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "PrintOnKot2",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "Kot1PrinterName",
                table: "BusinessSettings");

            migrationBuilder.DropColumn(
                name: "Kot2PrinterName",
                table: "BusinessSettings");

            migrationBuilder.DropColumn(
                name: "ReceiptPrinterName",
                table: "BusinessSettings");
        }
    }
}
