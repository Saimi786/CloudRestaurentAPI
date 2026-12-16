using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Application.Kitchen.Common;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.KitchenOrderTickets;

/// <summary>
/// One slip of paper for one kitchen station (grill, bar, …). A branch with no stations
/// set up has a single slip headed "Kitchen".
/// </summary>
/// <param name="Station">1-based position of the station, in the order the owner arranged them.</param>
/// <param name="PrinterName">
/// The station's printer, as the till's print agent names it; null when none is set, in
/// which case the till prints the slip on whatever it has.
/// </param>
public sealed record KotSlipDto(
    int Station, string Name, IReadOnlyList<KotLineDto> Lines, string? PrinterName = null, Guid? StationId = null);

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
/// "Send to kitchen": tell the kitchen what it has not been told about yet. That raises a
/// kitchen ticket (which is what the kitchen display shows) and hands back the same items
/// as slips, one per station, for the till to print — the server may be in a data centre,
/// and the printer is in the restaurant.
///
/// Slips also carry anything raised earlier that no till has printed yet: an item taken off
/// after it was sent, a voided order, an accepted online order.
///
/// With <paramref name="Reprint"/> the whole order comes back and nothing is recorded.
/// </summary>
public sealed record SendToKitchenCommand(Guid OrderId, bool Reprint) : IRequest<KotDto>, IExclusiveCommand;

public sealed class SendToKitchenHandler(IAppDbContext db, ICurrentUser currentUser, KitchenDispatcher kitchen)
    : IRequestHandler<SendToKitchenCommand, KotDto>
{
    private sealed record Item(Guid? StationId, KotLineDto Line);

    public async Task<KotDto> Handle(SendToKitchenCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);
        currentUser.EnsureCanAccess(order.BranchId);

        var lines = await db.Set<OrderLine>().Where(l => l.OrderId == order.Id).OrderBy(l => l.Id).ToListAsync(ct);
        var router = await kitchen.RouterAsync(order.BranchId, lines.Select(l => l.ProductId).Distinct().ToList(), ct);
        var items = new List<Item>();

        if (request.Reprint)
        {
            if (order.Status == OrderStatus.Voided)
                throw new BusinessRuleException("This order was voided; there is nothing to send to the kitchen.");

            var lineIds = lines.Select(l => l.Id).ToList();
            var modifiers = (await db.Set<OrderLineModifier>().AsNoTracking()
                    .Where(m => lineIds.Contains(m.OrderLineId))
                    .Select(m => new { m.OrderLineId, m.Name }).ToListAsync(ct))
                .GroupBy(m => m.OrderLineId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(m => m.Name).OrderBy(n => n).ToList());
            items.AddRange(lines.Select(l => new Item(
                router.StationFor(l.ProductId),
                new KotLineDto(l.Quantity, l.ProductName, modifiers.GetValueOrDefault(l.Id) ?? [], l.Notes))));
        }
        else
        {
            // A voided order has nothing new to make, but the kitchen may still be owed
            // the slip that tells it to stop.
            var fired = order.Status == OrderStatus.Voided ? null : await kitchen.FireAsync(order, lines, ct);

            var unprinted = await db.Set<KitchenTicket>()
                .Where(t => t.OrderId == order.Id && t.PrintedAt == null)
                .OrderBy(t => t.Sequence).ToListAsync(ct);
            if (fired is not null && !unprinted.Contains(fired)) unprinted.Add(fired);

            if (unprinted.Count == 0 && order.Status == OrderStatus.Voided)
                throw new BusinessRuleException("This order was voided; there is nothing to send to the kitchen.");

            var ticketIds = unprinted.Select(t => t.Id).ToList();
            var ticketLines = await db.Set<KitchenTicketLine>().AsNoTracking()
                .Where(l => ticketIds.Contains(l.KitchenTicketId)).ToListAsync(ct);
            ticketLines.AddRange(db.Set<KitchenTicketLine>().Local.Where(l => fired is not null && l.KitchenTicketId == fired.Id));

            foreach (var t in unprinted)
            {
                items.AddRange(ticketLines.Where(l => l.KitchenTicketId == t.Id).Select(l => new Item(
                    l.KitchenStationId,
                    new KotLineDto(l.Quantity, l.ProductName, l.ModifierList(), l.Notes))));
                t.MarkPrinted();
            }

            await db.SaveChangesAsync(ct);
            await kitchen.NotifyAsync(fired, ct);
        }

        // One slip per station, in the owner's order. A ticket line can name a station that
        // has since been switched off; those items fall back to the first slip.
        var slips = new List<KotSlipDto>();
        var known = router.Stations.Select(s => s.Id).ToHashSet();
        if (router.Stations.Count == 0)
        {
            if (items.Count > 0)
                slips.Add(new KotSlipDto(1, "Kitchen", items.Select(i => i.Line).ToList()));
        }
        else
        {
            var fallback = router.Stations[0].Id;
            for (var i = 0; i < router.Stations.Count; i++)
            {
                var station = router.Stations[i];
                var mine = items
                    .Where(x => (x.StationId is { } sid && known.Contains(sid) ? sid : fallback) == station.Id)
                    .Select(x => x.Line).ToList();
                if (mine.Count > 0)
                    slips.Add(new KotSlipDto(i + 1, station.Name, mine, station.PrinterName, station.Id));
            }
        }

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
}
