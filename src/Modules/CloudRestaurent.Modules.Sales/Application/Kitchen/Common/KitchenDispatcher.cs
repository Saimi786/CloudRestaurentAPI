using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Kitchen.Common;

/// <summary>
/// The one place that decides what the kitchen is told and which station makes it.
///
/// Routing: a product goes to its category's station (or the nearest parent category that
/// has one). Anything left unrouted goes to the branch's first station, because an item
/// nobody routed still has to be cooked. A branch with no stations has a single unnamed
/// kitchen.
///
/// None of these methods save; the caller saves once, then calls <see cref="NotifyAsync"/>.
/// </summary>
public sealed class KitchenDispatcher(IAppDbContext db, IKitchenNotifier notifier)
{
    public sealed record Station(Guid Id, string Name, string? PrinterName);

    public sealed class Router(IReadOnlyList<Station> stations, IReadOnlyDictionary<Guid, Guid?> productStation)
    {
        /// <summary>Active stations of the branch, in the order the owner arranged them.</summary>
        public IReadOnlyList<Station> Stations { get; } = stations;

        public Guid? StationFor(Guid productId) =>
            productStation.GetValueOrDefault(productId) ?? (Stations.Count > 0 ? Stations[0].Id : null);
    }

    public async Task<Router> RouterAsync(Guid branchId, IReadOnlyCollection<Guid> productIds, CancellationToken ct)
    {
        var stations = await db.Set<KitchenStation>().AsNoTracking()
            .Where(s => s.BranchId == branchId && s.IsActive)
            .OrderBy(s => s.DisplayOrder).ThenBy(s => s.Name)
            .Select(s => new Station(s.Id, s.Name, s.PrinterName))
            .ToListAsync(ct);

        var map = new Dictionary<Guid, Guid?>();
        if (stations.Count > 0 && productIds.Count > 0)
        {
            var live = stations.Select(s => s.Id).ToHashSet();
            var categories = await db.Set<Category>().AsNoTracking()
                .Select(c => new { c.Id, c.ParentCategoryId, c.KitchenStationId })
                .ToDictionaryAsync(c => c.Id, ct);
            // Read past the "active" filter: a product retired mid-service is still on the ticket.
            var products = await db.Set<Product>().AsNoTracking()
                .Where(p => productIds.Contains(p.Id))
                .Select(p => new { p.Id, p.CategoryId })
                .ToListAsync(ct);

            foreach (var p in products)
            {
                Guid? found = null;
                Guid? at = p.CategoryId;
                for (var depth = 0; at is { } id && depth < 10 && categories.TryGetValue(id, out var c); depth++)
                {
                    if (c.KitchenStationId is { } sid && live.Contains(sid)) { found = sid; break; }
                    at = c.ParentCategoryId;
                }
                map[p.Id] = found;
            }
        }
        return new Router(stations, map);
    }

    /// <summary>
    /// Raise a ticket for everything on the order the kitchen has not been told about (more
    /// of an item, or fewer of one it was already making), and record that it now has.
    /// Returns null when there is nothing new.
    /// </summary>
    /// <param name="lines">The order's lines, tracked — their sent quantity is updated.</param>
    public async Task<KitchenTicket?> FireAsync(Order order, IReadOnlyList<OrderLine> lines, CancellationToken ct)
    {
        var changed = lines.Where(l => l.Quantity != l.KitchenSentQuantity).ToList();
        if (changed.Count == 0) return null;

        var ticket = await NewTicketAsync(order, changed, l => l.Quantity - l.KitchenSentQuantity, ct);
        foreach (var line in changed) line.MarkSentToKitchen();
        return ticket;
    }

    /// <summary>
    /// Lines are being taken off the order. For the ones the kitchen was already making,
    /// raise a ticket telling it to stop. Call before the lines are deleted.
    /// </summary>
    public async Task<KitchenTicket?> CancelAsync(Order order, IReadOnlyList<OrderLine> removing, CancellationToken ct)
    {
        var sent = removing.Where(l => l.KitchenSentQuantity > 0).ToList();
        if (sent.Count == 0) return null;
        return await NewTicketAsync(order, sent, l => -l.KitchenSentQuantity, ct);
    }

    /// <summary>Take the order's unfinished tickets off the kitchen's screens (the order was voided).</summary>
    public async Task<IReadOnlyList<KitchenTicket>> WithdrawAsync(Guid orderId, CancellationToken ct)
    {
        var open = await db.Set<KitchenTicket>()
            .Where(t => t.OrderId == orderId && t.Status != KitchenTicketStatus.Served)
            .ToListAsync(ct);
        foreach (var t in open) t.MarkServed();
        return open;
    }

    public Task NotifyAsync(KitchenTicket? ticket, CancellationToken ct) =>
        ticket is null
            ? Task.CompletedTask
            : notifier.TicketChangedAsync(ticket.TenantId, ticket.BranchId, ticket.Id, ct);

    private async Task<KitchenTicket> NewTicketAsync(
        Order order, IReadOnlyList<OrderLine> lines, Func<OrderLine, decimal> quantity, CancellationToken ct)
    {
        var lineIds = lines.Select(l => l.Id).ToList();
        var modifiers = (await db.Set<OrderLineModifier>().AsNoTracking()
                .Where(m => lineIds.Contains(m.OrderLineId))
                .Select(m => new { m.OrderLineId, m.Name }).ToListAsync(ct))
            .GroupBy(m => m.OrderLineId)
            .ToDictionary(g => g.Key, g => g.Select(m => m.Name).OrderBy(n => n).ToList());

        var router = await RouterAsync(order.BranchId, lines.Select(l => l.ProductId).Distinct().ToList(), ct);

        var last = await db.Set<KitchenTicket>().AsNoTracking()
            .Where(t => t.OrderId == order.Id)
            .Select(t => (int?)t.Sequence).MaxAsync(ct) ?? 0;
        // Tickets added earlier in this unit of work are not in the database yet.
        var pending = db.Set<KitchenTicket>().Local.Where(t => t.OrderId == order.Id).Select(t => t.Sequence).DefaultIfEmpty(0).Max();

        var ticket = new KitchenTicket(Guid.NewGuid(), order.TenantId, order.Id, order.BranchId, Math.Max(last, pending) + 1);
        db.Set<KitchenTicket>().Add(ticket);
        foreach (var line in lines)
            db.Set<KitchenTicketLine>().Add(new KitchenTicketLine(
                Guid.NewGuid(), order.TenantId, ticket.Id, line.ProductName, quantity(line),
                modifiers.GetValueOrDefault(line.Id) ?? [], line.Notes, router.StationFor(line.ProductId)));
        return ticket;
    }
}
