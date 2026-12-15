using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Reports;

public sealed record SalesByTableRow(
    Guid TableId, string TableCode, int Capacity,
    int OrderCount, decimal Grand, decimal AverageOrder);

/// <summary>
/// Closed dine-in sales grouped by the table they were served at — which tables earn,
/// and which sit empty. Orders with no table (takeaway, delivery) are left out; they
/// are in the sales summary.
/// </summary>
public sealed record GetSalesByTableQuery(DateTimeOffset From, DateTimeOffset To, Guid? BranchId)
    : IRequest<IReadOnlyList<SalesByTableRow>>;

public sealed class GetSalesByTableHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetSalesByTableQuery, IReadOnlyList<SalesByTableRow>>
{
    public async Task<IReadOnlyList<SalesByTableRow>> Handle(GetSalesByTableQuery request, CancellationToken ct)
    {
        var orders = db.Set<Order>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Closed && o.TableId != null
                     && o.ClosedAt >= request.From && o.ClosedAt < request.To);

        if (request.BranchId is { } branchId)
        {
            currentUser.EnsureCanAccess(branchId);
            orders = orders.Where(o => o.BranchId == branchId);
        }
        else if (!currentUser.CanAccessAllBranches)
        {
            var allowed = currentUser.BranchIds;
            orders = orders.Where(o => allowed.Contains(o.BranchId));
        }

        var grouped = await orders
            .GroupBy(o => o.TableId!.Value)
            .Select(g => new { TableId = g.Key, Count = g.Count(), Grand = g.Sum(o => o.GrandTotalAmount) })
            .ToListAsync(ct);
        if (grouped.Count == 0) return [];

        var ids = grouped.Select(g => g.TableId).ToList();
        var tables = await db.Set<RestaurantTable>().AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .Select(t => new { t.Id, t.Code, t.Capacity })
            .ToDictionaryAsync(t => t.Id, ct);

        return grouped
            .OrderByDescending(g => g.Grand)
            .Select(g =>
            {
                var t = tables.GetValueOrDefault(g.TableId);
                return new SalesByTableRow(
                    g.TableId, t?.Code ?? "—", t?.Capacity ?? 0,
                    g.Count, g.Grand, Math.Round(g.Grand / g.Count, 2));
            })
            .ToList();
    }
}
