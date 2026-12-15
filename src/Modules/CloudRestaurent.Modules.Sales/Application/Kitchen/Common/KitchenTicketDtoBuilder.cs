using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Application.Kitchen.Dtos;
using CloudRestaurent.Modules.Sales.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Kitchen.Common;

internal static class KitchenTicketDtoBuilder
{
    public static async Task<KitchenTicketDto> BuildAsync(
        IAppDbContext db, KitchenTicket ticket, CancellationToken ct) =>
        (await BuildAsync(db, [ticket], ct)).FirstOrDefault()
        ?? throw new NotFoundException("Order", ticket.OrderId);

    /// <summary>
    /// Builds many tickets with a fixed number of queries. A ticket whose order no longer
    /// exists is left out rather than failing the whole screen.
    /// </summary>
    public static async Task<List<KitchenTicketDto>> BuildAsync(
        IAppDbContext db, IReadOnlyList<KitchenTicket> tickets, CancellationToken ct)
    {
        if (tickets.Count == 0) return [];

        var ticketIds = tickets.Select(t => t.Id).ToList();
        var orderIds = tickets.Select(t => t.OrderId).Distinct().ToList();
        var branchIds = tickets.Select(t => t.BranchId).Distinct().ToList();

        var orders = await db.Set<Order>().AsNoTracking()
            .Where(o => orderIds.Contains(o.Id))
            .Select(o => new { o.Id, o.OrderNumber, o.TableId, o.Type })
            .ToDictionaryAsync(o => o.Id, ct);
        var branches = await db.Set<Branch>().AsNoTracking()
            .Where(b => branchIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => b.Name, ct);
        var tableIds = orders.Values.Where(o => o.TableId != null).Select(o => o.TableId!.Value).Distinct().ToList();
        var tables = tableIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Set<RestaurantTable>().AsNoTracking()
                .Where(t => tableIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, t => t.Code, ct);

        var lines = (await db.Set<KitchenTicketLine>().AsNoTracking()
                .Where(l => ticketIds.Contains(l.KitchenTicketId))
                .ToListAsync(ct))
            .ToLookup(l => l.KitchenTicketId);
        var stations = await db.Set<KitchenStation>().AsNoTracking()
            .Where(s => branchIds.Contains(s.BranchId))
            .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var now = DateTimeOffset.UtcNow;
        var result = new List<KitchenTicketDto>(tickets.Count);
        foreach (var t in tickets)
        {
            if (!orders.TryGetValue(t.OrderId, out var order)) continue;

            var mine = lines[t.Id].ToList();
            var lineDtos = mine.Select(l => new KitchenTicketLineDto(
                l.ProductName, l.Quantity, l.Notes, l.KitchenStationId,
                l.KitchenStationId is { } sid ? stations.GetValueOrDefault(sid) : null,
                l.ModifierList())).ToList();
            var involved = mine.Where(l => l.KitchenStationId != null)
                .Select(l => l.KitchenStationId!.Value).Distinct().ToList();

            result.Add(new KitchenTicketDto(
                t.Id, t.OrderId, order.OrderNumber,
                t.BranchId, branches.GetValueOrDefault(t.BranchId) ?? "",
                order.TableId is { } tid ? tables.GetValueOrDefault(tid) : null,
                order.Type, order.Type.ToString(),
                t.Status, t.Status.ToString(),
                t.OpenedAt, t.ReadyAt, t.ServedAt,
                (int)Math.Round((now - t.OpenedAt).TotalMinutes),
                involved, t.GetBumpedStations(), lineDtos,
                t.Sequence,
                mine.Count > 0 && mine.All(l => l.Quantity < 0)));
        }
        return result;
    }
}
