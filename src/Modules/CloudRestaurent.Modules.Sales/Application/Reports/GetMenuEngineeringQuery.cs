using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Catalog.Application.Recipes.Common;
using CloudRestaurent.Modules.Catalog.Domain.Recipes;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;

namespace CloudRestaurent.Modules.Sales.Application.Reports;

public sealed record MenuEngineeringRow(
    Guid ProductId, string Sku, string Name,
    decimal QuantitySold, decimal Revenue,
    /// <summary>Share of all units sold in the period, 0–100.</summary>
    decimal MixPercent,
    decimal? UnitCost,
    /// <summary>What one unit contributes after its cost. Null when the product has no cost price.</summary>
    decimal? UnitMargin,
    decimal? TotalMargin,
    /// <summary>Star, Plowhorse, Puzzle or Dog; "No cost" when neither the product nor its recipe gives a cost.</summary>
    string Class);

public sealed record MenuEngineeringDto(
    DateTimeOffset From, DateTimeOffset To,
    /// <summary>An item is "popular" at or above this share of units sold.</summary>
    decimal PopularityThresholdPercent,
    /// <summary>An item is "profitable" at or above this margin per unit.</summary>
    decimal AverageUnitMargin,
    IReadOnlyList<MenuEngineeringRow> Rows);

/// <summary>
/// The classic menu-engineering grid: every item sold in the period placed by how often
/// it sells and how much each sale earns.
///
/// Popular means at least 70% of an even share of the mix (the standard Kasavana–Smith
/// cut-off). Profitable means a unit margin at or above the average margin of a unit
/// sold. Margin is selling price actually achieved minus the product's cost price, so
/// items with no cost price recorded can't be classified and say so rather than being
/// guessed at.
/// </summary>
public sealed record GetMenuEngineeringQuery(DateTimeOffset From, DateTimeOffset To, Guid? BranchId)
    : IRequest<MenuEngineeringDto>;

public sealed class GetMenuEngineeringHandler(
    IAppDbContext db, ICurrentUser currentUser, RecipeCostCalculator recipeCosting)
    : IRequestHandler<GetMenuEngineeringQuery, MenuEngineeringDto>
{
    public async Task<MenuEngineeringDto> Handle(GetMenuEngineeringQuery request, CancellationToken ct)
    {
        var orders = db.Set<Order>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Closed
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

        var sold = await (
            from l in db.Set<OrderLine>().AsNoTracking()
            join o in orders on l.OrderId equals o.Id
            group l by l.ProductId into g
            select new
            {
                ProductId = g.Key,
                Quantity = g.Sum(l => l.Quantity),
                Revenue = g.Sum(l => l.LineSubtotal)
            }).ToListAsync(ct);

        if (sold.Count == 0)
            return new MenuEngineeringDto(request.From, request.To, 0, 0, []);

        var ids = sold.Select(s => s.ProductId).ToList();
        var productRows = await db.Set<Product>().AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.Sku, p.Name, OwnCost = EF.Property<decimal?>(p, "CostPriceAmount") })
            .ToListAsync(ct);

        // A dish made from a recipe costs what its ingredients cost. That is used when
        // the dish has no cost price of its own, which is the normal case for menu items.
        var recipeOf = (await db.Set<Recipe>().AsNoTracking()
                .Where(r => r.IsActive && ids.Contains(r.ProductId))
                .Select(r => new { r.Id, r.ProductId })
                .ToListAsync(ct))
            .GroupBy(r => r.ProductId).ToDictionary(g => g.Key, g => g.First().Id);
        var recipeCosts = await recipeCosting.ComputeAsync(recipeOf.Values.ToList(), ct);
        decimal? RecipeCost(Guid productId) =>
            recipeOf.TryGetValue(productId, out var rid)
            && recipeCosts.TryGetValue(rid, out var rc) && rc.Complete
                ? Math.Round(rc.CostPerPortion, 2) : null;

        var products = productRows.ToDictionary(
            p => p.Id,
            p => new { p.Id, p.Sku, p.Name, Cost = p.OwnCost ?? RecipeCost(p.Id) });

        var totalQty = sold.Sum(s => s.Quantity);
        var popularity = Math.Round(100m / sold.Count * 0.7m, 2);

        var costed = sold
            .Select(s => new { s, Cost = products.GetValueOrDefault(s.ProductId)?.Cost })
            .Where(x => x.Cost is not null && x.s.Quantity > 0)
            .ToList();
        var costedQty = costed.Sum(x => x.s.Quantity);
        var averageMargin = costedQty == 0
            ? 0
            : Math.Round(costed.Sum(x => x.s.Revenue - x.s.Quantity * x.Cost!.Value) / costedQty, 2);

        var rows = sold.Select(s =>
        {
            var p = products.GetValueOrDefault(s.ProductId);
            var mix = totalQty == 0 ? 0 : Math.Round(s.Quantity / totalQty * 100m, 2);
            decimal? unitMargin = p?.Cost is { } cost && s.Quantity > 0
                ? Math.Round(s.Revenue / s.Quantity - cost, 2)
                : null;

            var popular = mix >= popularity;
            var cls = unitMargin is not { } m ? "No cost"
                : (popular, m >= averageMargin) switch
                {
                    (true, true)   => "Star",
                    (true, false)  => "Plowhorse",
                    (false, true)  => "Puzzle",
                    (false, false) => "Dog"
                };

            return new MenuEngineeringRow(
                s.ProductId, p?.Sku ?? "", p?.Name ?? "—",
                s.Quantity, s.Revenue, mix,
                p?.Cost, unitMargin,
                unitMargin is { } um ? Math.Round(um * s.Quantity, 2) : null,
                cls);
        })
        .OrderByDescending(r => r.TotalMargin ?? decimal.MinValue)
        .ThenByDescending(r => r.Revenue)
        .ToList();

        return new MenuEngineeringDto(request.From, request.To, popularity, averageMargin, rows);
    }
}
