using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Inventory.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using ProductBranch = CloudRestaurent.Modules.Catalog.Domain.ProductBranch;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Inventory.Application.Queries;

public sealed record LowStockRowDto(
    Guid BranchId,
    string BranchName,
    Guid ProductId,
    string ProductSku,
    string ProductName,
    string ProductUnitCode,
    decimal Quantity,
    decimal ReorderPoint,
    /// <summary>How far below the reorder point the branch is — the least to buy to get back to it.</summary>
    decimal Shortfall,
    /// <summary>Nothing left to sell (zero or oversold), as opposed to merely running low.</summary>
    bool IsOutOfStock);

/// <summary>
/// Stock-tracked products at or below their reorder point, per branch.
///
/// A product that has never had a stock movement at a branch has no balance row there,
/// and reading only balances would hide exactly the items most in need of ordering. So
/// this starts from the products and treats a missing balance as zero.
/// </summary>
public sealed record GetLowStockQuery(Guid? BranchId = null) : IRequest<IReadOnlyList<LowStockRowDto>>;

public sealed class GetLowStockHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetLowStockQuery, IReadOnlyList<LowStockRowDto>>
{
    public async Task<IReadOnlyList<LowStockRowDto>> Handle(GetLowStockQuery request, CancellationToken ct)
    {
        var branchQuery = db.Set<Branch>().AsNoTracking().Where(b => b.IsActive);
        if (request.BranchId is { } scopedBranch)
        {
            currentUser.EnsureCanAccess(scopedBranch);
            branchQuery = branchQuery.Where(b => b.Id == scopedBranch);
        }
        else if (!currentUser.CanAccessAllBranches)
        {
            var allowed = currentUser.BranchIds;
            branchQuery = branchQuery.Where(b => allowed.Contains(b.Id));
        }
        var branches = await branchQuery.Select(b => new { b.Id, b.Name }).ToListAsync(ct);
        if (branches.Count == 0) return [];

        var products = await (
            from p in db.Set<Product>().AsNoTracking()
            join u in db.Set<Unit>().AsNoTracking() on p.UnitId equals u.Id
            where p.IsActive && p.IsStockTracked && p.ReorderPoint != null
            select new
            {
                p.Id, p.Sku, p.Name, UnitCode = u.Code,
                ReorderPoint = p.ReorderPoint!.Value,
                p.IsAvailableAtAllBranches
            }).ToListAsync(ct);
        if (products.Count == 0) return [];

        var productIds = products.Select(p => p.Id).ToList();
        var branchIds = branches.Select(b => b.Id).ToList();

        var balances = (await db.Set<StockBalance>().AsNoTracking()
                .Where(b => branchIds.Contains(b.BranchId) && productIds.Contains(b.ProductId))
                .Select(b => new { b.BranchId, b.ProductId, b.Quantity })
                .ToListAsync(ct))
            .ToDictionary(b => (b.BranchId, b.ProductId), b => b.Quantity);

        // Restricted products are only expected at the branches they're sold at; without
        // this every outlet that doesn't carry an item would report it as out of stock.
        var restrictedIds = products.Where(p => !p.IsAvailableAtAllBranches).Select(p => p.Id).ToList();
        var soldAt = restrictedIds.Count == 0
            ? []
            : (await db.Set<ProductBranch>().AsNoTracking()
                    .Where(pb => restrictedIds.Contains(pb.ProductId))
                    .Select(pb => new { pb.BranchId, pb.ProductId })
                    .ToListAsync(ct))
                .Select(pb => (pb.BranchId, pb.ProductId))
                .ToHashSet();

        var rows = new List<LowStockRowDto>();
        foreach (var branch in branches)
        {
            foreach (var p in products)
            {
                if (!p.IsAvailableAtAllBranches && !soldAt.Contains((branch.Id, p.Id))) continue;

                var qty = balances.GetValueOrDefault((branch.Id, p.Id));
                if (qty > p.ReorderPoint) continue;

                rows.Add(new LowStockRowDto(
                    branch.Id, branch.Name,
                    p.Id, p.Sku ?? "", p.Name, p.UnitCode,
                    qty, p.ReorderPoint,
                    p.ReorderPoint - qty,
                    qty <= 0));
            }
        }

        // Empty shelves first, then whatever is furthest below its reorder point.
        return rows
            .OrderByDescending(r => r.IsOutOfStock)
            .ThenByDescending(r => r.ReorderPoint == 0 ? 0 : r.Shortfall / r.ReorderPoint)
            .ThenBy(r => r.ProductName)
            .ToList();
    }
}
