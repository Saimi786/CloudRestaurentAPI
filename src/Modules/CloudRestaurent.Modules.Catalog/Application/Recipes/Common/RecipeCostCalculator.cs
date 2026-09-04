using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Catalog.Domain.Recipes;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Catalog.Application.Recipes.Common;

/// <summary>
/// What one portion of a dish costs, derived from the current price of its ingredients.
///
/// Deliberately <b>never stored</b>. A recipe's cost is a function of today's ingredient
/// prices, so it is recomputed on every read — reprice a sack of flour and every dish that
/// uses it is dearer immediately, with nothing to refresh and no snapshot to go stale.
///
/// The per-ingredient figure uses the same arithmetic that deducts stock at order close, so
/// the quantity being costed is exactly the quantity that will leave the shelf:
///   qty × (fromUnit ÷ productUnit) ÷ batchYield ÷ (yield% ÷ 100)
///
/// Price source: the ingredient's <c>CostPrice</c> when set, otherwise its <c>BasePrice</c>.
/// Ingredients are bought, not sold, so many tenants only ever fill in one of the two —
/// falling back keeps the costing meaningful either way.
/// </summary>
public sealed class RecipeCostCalculator(IAppDbContext db)
{
    public sealed record IngredientCost(
        Guid RecipeIngredientId,
        decimal QuantityPerPortion,
        string ProductUnitCode,
        decimal UnitCost,
        decimal LineCost,
        bool PriceMissing);

    public sealed record RecipeCost(
        decimal CostPerPortion,
        bool Complete,
        IReadOnlyList<IngredientCost> Lines)
    {
        public static readonly RecipeCost Empty = new(0m, false, []);
    }

    /// <summary>Cost per portion for each requested recipe, keyed by recipe id.</summary>
    public async Task<Dictionary<Guid, RecipeCost>> ComputeAsync(
        IReadOnlyCollection<Guid> recipeIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, RecipeCost>();
        if (recipeIds.Count == 0) return result;

        var recipes = await db.Set<Recipe>().AsNoTracking()
            .Where(r => recipeIds.Contains(r.Id))
            .Select(r => new { r.Id, r.BatchYield })
            .ToListAsync(ct);

        var ingredients = await db.Set<RecipeIngredient>().AsNoTracking()
            .Where(i => recipeIds.Contains(i.RecipeId))
            .ToListAsync(ct);

        if (ingredients.Count == 0)
        {
            foreach (var r in recipes) result[r.Id] = RecipeCost.Empty;
            return result;
        }

        var productIds = ingredients.Select(i => i.IngredientProductId).Distinct().ToList();
        // CostPrice is Ignore()d on the entity and lives in shadow columns, so it must be
        // read through EF.Property — product.CostPrice is always null on a loaded entity.
        var products = await db.Set<Product>().AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .Select(p => new
            {
                p.Id,
                p.UnitId,
                CostAmount = EF.Property<decimal?>(p, "CostPriceAmount"),
                BaseAmount = p.BasePrice.Amount
            })
            .ToDictionaryAsync(p => p.Id, ct);

        var unitIds = ingredients.Select(i => i.UnitId)
            .Concat(products.Values.Select(p => p.UnitId))
            .Distinct().ToList();
        var units = await db.Set<Unit>().AsNoTracking()
            .Where(u => unitIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, ct);

        var byRecipe = ingredients.GroupBy(i => i.RecipeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var r in recipes)
        {
            if (!byRecipe.TryGetValue(r.Id, out var rows) || rows.Count == 0)
            {
                result[r.Id] = RecipeCost.Empty;
                continue;
            }

            var batch = r.BatchYield > 0 ? r.BatchYield : 1m;
            var lines = new List<IngredientCost>(rows.Count);
            var total = 0m;
            var complete = true;

            foreach (var ing in rows)
            {
                if (!products.TryGetValue(ing.IngredientProductId, out var product) ||
                    !units.TryGetValue(ing.UnitId, out var fromUnit) ||
                    !units.TryGetValue(product.UnitId, out var productUnit) ||
                    productUnit.ConversionFactor == 0)
                {
                    complete = false;
                    continue;
                }

                var yieldPct = ing.YieldPercent > 0 ? ing.YieldPercent : 100m;
                var qtyPerPortion = ing.Quantity
                    * fromUnit.ConversionFactor / productUnit.ConversionFactor
                    / batch
                    / (yieldPct / 100m);

                // Cost first, list price second — see the class remarks.
                var unitCost = product.CostAmount ?? product.BaseAmount;
                var priceMissing = unitCost <= 0m;
                if (priceMissing) complete = false;

                var lineCost = Math.Round(qtyPerPortion * unitCost, 4, MidpointRounding.AwayFromZero);
                total += lineCost;

                lines.Add(new IngredientCost(
                    ing.Id, qtyPerPortion, productUnit.Code, unitCost, lineCost, priceMissing));
            }

            result[r.Id] = new RecipeCost(
                Math.Round(total, 4, MidpointRounding.AwayFromZero), complete, lines);
        }

        foreach (var id in recipeIds)
            result.TryAdd(id, RecipeCost.Empty);

        return result;
    }
}
