using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Catalog.Domain.Recipes;
using CloudRestaurent.Modules.Inventory.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Common;

/// <summary>
/// Refuses an order line that would push a protected product's stock below zero.
///
/// "Protected" means <c>IsStockTracked &amp;&amp; !AllowNegativeStock</c>. Everything else
/// is free to oversell, which is the default and the historical behaviour — a rush where
/// nobody had time to key in the delivery must not stop the till.
///
/// The check runs at add-line time so the cashier hears about it before quoting a price,
/// and it accounts for what the same order has already reserved: adding one unit five
/// times must fail on the sixth, not pass five times because each check saw the same
/// untouched balance.
///
/// Deliberately mirrors the deduction logic in <c>CloseOrderCommand</c> — combos expand to
/// components, dishes resolve through their recipe, and unit conversion plus batch and prep
/// yield are applied — so what is checked here is what will actually be deducted later.
/// </summary>
public sealed class StockAvailabilityChecker(IAppDbContext db)
{
    /// <summary>
    /// Throws <see cref="BusinessRuleException"/> when adding <paramref name="quantity"/> of
    /// <paramref name="productId"/> to this order would oversell a protected product.
    /// </summary>
    public async Task EnsureCanSellAsync(
        Order order, Guid productId, decimal quantity, CancellationToken ct,
        IReadOnlyList<(Guid ProductId, decimal Quantity, Guid UnitId)>? options = null)
    {
        // What this new line needs, keyed by the product that actually leaves the shelf.
        var required = await ResolveRequirementsAsync([(productId, quantity)], ct);
        await AddOptionsAsync(required, options ?? [], ct);
        if (required.Count == 0) return;

        // Only products that opted out of overselling can block anything.
        var ids = required.Keys.ToList();
        var protectedProducts = await db.Set<Product>().AsNoTracking()
            .Where(p => ids.Contains(p.Id) && p.IsStockTracked && !p.AllowNegativeStock)
            .Select(p => new { p.Id, p.Name, p.UnitId })
            .ToListAsync(ct);
        if (protectedProducts.Count == 0) return;

        // Add what the rest of this order already committed against the same products.
        var existingLines = await db.Set<OrderLine>().AsNoTracking()
            .Where(l => l.OrderId == order.Id)
            .Select(l => new { l.ProductId, l.Quantity })
            .ToListAsync(ct);
        var committed = await ResolveRequirementsAsync(
            existingLines.Select(l => (l.ProductId, l.Quantity)).ToList(), ct);
        var existingOptions = await (
            from m in db.Set<OrderLineModifier>().AsNoTracking()
            join l in db.Set<OrderLine>().AsNoTracking() on m.OrderLineId equals l.Id
            where l.OrderId == order.Id && m.IngredientProductId != null
            select new { Id = m.IngredientProductId!.Value, Each = m.IngredientQuantity!.Value, l.Quantity, Unit = m.IngredientUnitId!.Value })
            .ToListAsync(ct);
        await AddOptionsAsync(committed, existingOptions.Select(o => (o.Id, o.Each * o.Quantity, o.Unit)).ToList(), ct);

        var protectedIds = protectedProducts.Select(p => p.Id).ToList();
        var balances = await db.Set<StockBalance>().AsNoTracking()
            .Where(b => b.BranchId == order.BranchId && protectedIds.Contains(b.ProductId))
            .ToDictionaryAsync(b => b.ProductId, b => b.Quantity, ct);

        var units = await db.Set<Unit>().AsNoTracking()
            .Where(u => protectedProducts.Select(p => p.UnitId).Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Code, ct);

        foreach (var p in protectedProducts)
        {
            var need = required[p.Id] + committed.GetValueOrDefault(p.Id, 0m);
            var have = balances.GetValueOrDefault(p.Id, 0m);
            if (have + 0.0001m >= need) continue;

            var unit = units.GetValueOrDefault(p.UnitId, "");
            throw new BusinessRuleException(
                $"Not enough stock for '{p.Name}'. This order needs {Trim(need)} {unit} " +
                $"and only {Trim(have)} {unit} is on hand at this branch. " +
                "Record the purchase, or tick 'Allow selling below zero' on the product.");
        }
    }

    /// <summary>
    /// Turn order lines into the quantities that actually leave stock, in each product's
    /// own unit: combos expand to components, dishes resolve through their recipes, and
    /// anything else stands for itself.
    /// </summary>
    private async Task<Dictionary<Guid, decimal>> ResolveRequirementsAsync(
        IReadOnlyList<(Guid ProductId, decimal Quantity)> lines, CancellationToken ct)
    {
        var result = new Dictionary<Guid, decimal>();
        if (lines.Count == 0) return result;

        var lineProductIds = lines.Select(l => l.ProductId).Distinct().ToList();

        // 1) Expand combos one level — nesting is rejected at authoring time.
        var comboParents = await db.Set<Product>().AsNoTracking()
            .Where(p => lineProductIds.Contains(p.Id) && p.Type == ProductType.Combo)
            .Select(p => p.Id)
            .ToListAsync(ct);

        var expanded = new List<(Guid ProductId, decimal Quantity)>();
        if (comboParents.Count > 0)
        {
            var components = await db.Set<ComboComponent>().AsNoTracking()
                .Where(c => comboParents.Contains(c.ParentProductId))
                .ToListAsync(ct);
            var byParent = components.GroupBy(c => c.ParentProductId)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var (pid, qty) in lines)
            {
                if (byParent.TryGetValue(pid, out var parts))
                    foreach (var c in parts)
                        expanded.Add((c.ComponentProductId, c.Quantity * qty));
                else
                    expanded.Add((pid, qty));
            }
        }
        else
        {
            expanded.AddRange(lines);
        }

        // 2) Resolve recipes for whatever remains.
        var expandedIds = expanded.Select(l => l.ProductId).Distinct().ToList();
        var recipes = await db.Set<Recipe>().AsNoTracking()
            .Where(r => r.IsActive && expandedIds.Contains(r.ProductId))
            .ToListAsync(ct);
        var recipeByProduct = recipes.ToDictionary(r => r.ProductId);

        var ingredients = recipes.Count == 0
            ? []
            : await db.Set<RecipeIngredient>().AsNoTracking()
                .Where(i => recipes.Select(r => r.Id).Contains(i.RecipeId))
                .ToListAsync(ct);
        var ingredientsByRecipe = ingredients.GroupBy(i => i.RecipeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Units for the conversion, and the ingredient products' own primary units.
        var ingredientProductIds = ingredients.Select(i => i.IngredientProductId).Distinct().ToList();
        var ingredientProducts = ingredientProductIds.Count == 0
            ? new Dictionary<Guid, Guid>()
            : await db.Set<Product>().AsNoTracking()
                .Where(p => ingredientProductIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.UnitId, ct);

        var unitIds = ingredients.Select(i => i.UnitId)
            .Concat(ingredientProducts.Values)
            .Distinct().ToList();
        var factors = unitIds.Count == 0
            ? new Dictionary<Guid, decimal>()
            : await db.Set<Unit>().AsNoTracking()
                .Where(u => unitIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.ConversionFactor, ct);

        foreach (var (pid, qty) in expanded)
        {
            if (recipeByProduct.TryGetValue(pid, out var recipe) &&
                ingredientsByRecipe.TryGetValue(recipe.Id, out var ingreds))
            {
                var batch = recipe.BatchYield > 0 ? recipe.BatchYield : 1m;
                foreach (var ing in ingreds)
                {
                    if (!ingredientProducts.TryGetValue(ing.IngredientProductId, out var prodUnitId)) continue;
                    if (!factors.TryGetValue(ing.UnitId, out var from)) continue;
                    if (!factors.TryGetValue(prodUnitId, out var to) || to == 0) continue;

                    var yieldPct = ing.YieldPercent > 0 ? ing.YieldPercent : 100m;
                    var perItem = ing.Quantity * from / to / batch / (yieldPct / 100m);
                    Add(result, ing.IngredientProductId, perItem * qty);
                }
            }
            else
            {
                // No recipe — the product itself is what leaves the shelf.
                Add(result, pid, qty);
            }
        }

        return result;
    }

    /// <summary>Add what chosen options use, converted to each product's own unit.</summary>
    private async Task AddOptionsAsync(
        Dictionary<Guid, decimal> map, IReadOnlyList<(Guid ProductId, decimal Quantity, Guid UnitId)> options, CancellationToken ct)
    {
        if (options.Count == 0) return;
        var ids = options.Select(o => o.ProductId).Distinct().ToList();
        var productUnits = await db.Set<Product>().AsNoTracking().Where(p => ids.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.UnitId, ct);
        var unitIds = options.Select(o => o.UnitId).Concat(productUnits.Values).Distinct().ToList();
        var factors = await db.Set<Unit>().AsNoTracking().Where(u => unitIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.ConversionFactor, ct);
        foreach (var (id, quantity, unitId) in options)
            if (productUnits.TryGetValue(id, out var own)
                && factors.TryGetValue(unitId, out var from) && factors.TryGetValue(own, out var to) && to != 0)
                Add(map, id, quantity * from / to);
    }

    private static void Add(Dictionary<Guid, decimal> map, Guid key, decimal value) =>
        map[key] = map.GetValueOrDefault(key, 0m) + value;

    private static string Trim(decimal value) =>
        value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}
