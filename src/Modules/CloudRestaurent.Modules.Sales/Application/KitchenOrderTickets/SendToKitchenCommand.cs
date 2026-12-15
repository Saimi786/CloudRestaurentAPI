using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.KitchenOrderTickets;

/// <summary>
/// One slip of paper for one place in the kitchen. A business has up to two (KOT 1 and
/// KOT 2 — typically the hot kitchen and the bar); each product says which it belongs on.
/// </summary>
/// <param name="PrinterName">
/// The printer configured for this station, as the till's operating system names it; null
/// when none is set, in which case the till prints the slip on whatever it has.
/// </param>
public sealed record KotSlipDto(int Station, string Name, IReadOnlyList<KotLineDto> Lines, string? PrinterName = null);

/// <param name="Quantity">Negative when the kitchen must take that many off an item it was already told to make.</param>
public sealed record KotLineDto(decimal Quantity, string ProductName, IReadOnlyList<string> Modifiers, string? Notes);

public sealed record KotDto(
    Guid OrderId,
    string? OrderNumber,
    string TypeName,
    string? TableCode,
    string? CustomerName,
    string? ServiceStaffName,
    string? OrderNotes,
    DateTimeOffset PrintedAt,
    bool IsReprint,
    IReadOnlyList<KotSlipDto> Slips);

/// <summary>
/// "Send to kitchen": hand back what the kitchen has not been told about yet, and record
/// that it now has. The slip is printed by whoever asked (the till's own printer), which
/// is why this returns content instead of talking to a printer — the server may be in a
/// data centre, and the printer is on the restaurant's counter.
///
/// With <paramref name="Reprint"/> the whole order comes back and nothing is recorded.
/// </summary>
public sealed record SendToKitchenCommand(Guid OrderId, bool Reprint) : IRequest<KotDto>;

public sealed class SendToKitchenHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<SendToKitchenCommand, KotDto>
{
    public async Task<KotDto> Handle(SendToKitchenCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);
        currentUser.EnsureCanAccess(order.BranchId);
        if (order.Status == OrderStatus.Voided)
            throw new BusinessRuleException("This order was voided; there is nothing to send to the kitchen.");

        var lines = await db.Set<OrderLine>().Where(l => l.OrderId == order.Id).OrderBy(l => l.Id).ToListAsync(ct);
        var lineIds = lines.Select(l => l.Id).ToList();
        var modifiers = (await db.Set<OrderLineModifier>().AsNoTracking()
                .Where(m => lineIds.Contains(m.OrderLineId))
                .Select(m => new { m.OrderLineId, m.Name }).ToListAsync(ct))
            .GroupBy(m => m.OrderLineId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(m => m.Name).OrderBy(n => n).ToList());

        var productIds = lines.Select(l => l.ProductId).Distinct().ToList();
        // Read past the "active" filter: a product retired mid-service is still on the ticket.
        var routing = await db.Set<Product>().AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .Select(p => new { p.Id, p.PrintOnKot1, p.PrintOnKot2 })
            .ToDictionaryAsync(p => p.Id, ct);

        var settings = await db.Set<BusinessSettings>().AsNoTracking().FirstOrDefaultAsync(ct);

        var slip1 = new List<KotLineDto>();
        var slip2 = new List<KotLineDto>();
        foreach (var line in lines)
        {
            var qty = request.Reprint ? line.Quantity : line.Quantity - line.KitchenSentQuantity;
            if (qty == 0) continue;

            var dto = new KotLineDto(qty, line.ProductName,
                modifiers.GetValueOrDefault(line.Id) ?? [], line.Notes);
            var route = routing.GetValueOrDefault(line.ProductId);
            var on2 = route?.PrintOnKot2 ?? false;
            // An item nobody routed still has to be cooked: it goes on the first slip.
            var on1 = (route?.PrintOnKot1 ?? false) || !on2;
            if (on1) slip1.Add(dto);
            if (on2) slip2.Add(dto);

            if (!request.Reprint) line.MarkSentToKitchen();
        }

        if (!request.Reprint) await db.SaveChangesAsync(ct);

        var slips = new List<KotSlipDto>();
        // The slip is headed by what the station is, not by the model of its printer.
        if (slip1.Count > 0) slips.Add(new KotSlipDto(1, "Kitchen", slip1, Printer(settings?.Kot1PrinterName)));
        if (slip2.Count > 0) slips.Add(new KotSlipDto(2, "KOT 2", slip2, Printer(settings?.Kot2PrinterName)));

        string? tableCode = null;
        if (order.TableId is { } tableId)
            tableCode = await db.Set<RestaurantTable>().AsNoTracking()
                .Where(t => t.Id == tableId).Select(t => t.Code).FirstOrDefaultAsync(ct);

        string? customerName = null;
        if (order.CustomerId is { } customerId)
            customerName = await db.Set<Customer>().AsNoTracking()
                .Where(c => c.Id == customerId).Select(c => c.FullName).FirstOrDefaultAsync(ct);

        return new KotDto(
            order.Id, order.OrderNumber, order.Type.ToString(), tableCode, customerName,
            order.ServiceStaffName, order.Notes, DateTimeOffset.UtcNow, request.Reprint, slips);
    }

    private static string? Printer(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
}
