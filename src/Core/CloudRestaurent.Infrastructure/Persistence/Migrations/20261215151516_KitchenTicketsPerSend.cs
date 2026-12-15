using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CloudRestaurent.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class KitchenTicketsPerSend : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_KitchenTickets_OrderId",
                table: "KitchenTickets");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PrintedAt",
                table: "KitchenTickets",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Sequence",
                table: "KitchenTickets",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "PrinterName",
                table: "KitchenStations",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "KitchenTicketLines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    KitchenTicketId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProductName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Quantity = table.Column<decimal>(type: "decimal(18,6)", precision: 18, scale: 6, nullable: false),
                    Modifiers = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    KitchenStationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KitchenTicketLines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KitchenTicketLines_KitchenTickets_KitchenTicketId",
                        column: x => x.KitchenTicketId,
                        principalTable: "KitchenTickets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_KitchenTickets_OrderId_Sequence",
                table: "KitchenTickets",
                columns: new[] { "OrderId", "Sequence" });

            migrationBuilder.CreateIndex(
                name: "IX_KitchenTicketLines_KitchenTicketId",
                table: "KitchenTicketLines",
                column: "KitchenTicketId");

            migrationBuilder.CreateIndex(
                name: "IX_KitchenTicketLines_TenantId",
                table: "KitchenTicketLines",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_KitchenTicketLines_TenantId_KitchenTicketId",
                table: "KitchenTicketLines",
                columns: new[] { "TenantId", "KitchenTicketId" });

            // Tickets from the old model (one empty ticket per order, items read live from
            // the order) have nothing on them now. Retire them so no kitchen screen shows
            // blank cards, and drop any whose order no longer exists.
            migrationBuilder.Sql(
                "DELETE t FROM KitchenTickets t WHERE NOT EXISTS (SELECT 1 FROM Orders o WHERE o.Id = t.OrderId);");
            migrationBuilder.Sql(
                "UPDATE KitchenTickets SET Status = 3, Sequence = 1, PrintedAt = SYSDATETIMEOFFSET(), " +
                "ServedAt = COALESCE(ServedAt, SYSDATETIMEOFFSET());");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KitchenTicketLines");

            migrationBuilder.DropIndex(
                name: "IX_KitchenTickets_OrderId_Sequence",
                table: "KitchenTickets");

            migrationBuilder.DropColumn(
                name: "PrintedAt",
                table: "KitchenTickets");

            migrationBuilder.DropColumn(
                name: "Sequence",
                table: "KitchenTickets");

            migrationBuilder.DropColumn(
                name: "PrinterName",
                table: "KitchenStations");

            migrationBuilder.CreateIndex(
                name: "IX_KitchenTickets_OrderId",
                table: "KitchenTickets",
                column: "OrderId",
                unique: true);
        }
    }
}
