using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Sales.Application.Rewards;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Catalog.Domain.Recipes;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Domain;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

/// <summary>
/// Close a ticket. <paramref name="OnCredit"/> settles it against the customer's account
/// instead of demanding the money now — the "credit sale" every POS offers a regular.
/// </summary>
public sealed record CloseOrderCommand(Guid OrderId, bool OnCredit = false) : IRequest<OrderDto>;

public sealed class CloseOrderHandler(
    IAppDbContext db,
    ITenantContext tenantContext,
    IKitchenNotifier kitchen,
    ILedgerPoster ledger,
    ICurrentUser currentUser)
    : IRequestHandler<CloseOrderCommand, OrderDto>
{
    public async Task<OrderDto> Handle(CloseOrderCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);
        currentUser.EnsureCanAccess(order.BranchId);

        if (order.Status != OrderStatus.Open)
            throw new BusinessRuleException($"Order is {order.Status}; only Open orders can be closed.");

        // Lines + payments live in the DB (we add them via DbSet, not via the Order's nav
        // collection — workaround for the EF concurrency issue). Total lines + their
        // modifiers separately and combine in memory; SQL Server rejects a nested SUM that
        // references more than one outer column in one expression.
        var lines = await db.Set<OrderLine>().AsNoTracking()
            .Where(l => l.OrderId == order.Id)
            .Select(l => new { l.Id, l.Quantity, UnitPrice = l.UnitPrice.Amount })
            .ToListAsync(ct);

        if (lines.Count == 0)
            throw new BusinessRuleException("Cannot close an order with no lines.");

        var lineIds = lines.Select(l => l.Id).ToList();
        var modifierTotals = (await db.Set<OrderLineModifier>().AsNoTracking()
                .Where(m => lineIds.Contains(m.OrderLineId))
                .Select(m => new { m.OrderLineId, m.PriceAdjustment.Amount })
                .ToListAsync(ct))
            .GroupBy(m => m.OrderLineId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        // What the customer owes is the order's own total: items plus tax, less any
        // discount, promotion or redeemed points. (Summing the lines alone refused every
        // discounted bill and let taxed ones close with the tax unpaid.)
        var grandTotal = order.GrandTotalAmount;

        var paidTotal = await db.Set<Payment>().AsNoTracking()
            .Where(p => p.OrderId == order.Id)
            .SumAsync(p => (decimal?)p.Amount.Amount, ct) ?? 0m;

        var owing = grandTotal - paidTotal;

        if (request.OnCredit)
        {
            if (owing <= 0.0001m)
                throw new BusinessRuleException(
                    "Nothing is owing — close this sale normally rather than on credit.");
            if (order.CustomerId is not { } creditCustomerId)
                throw new BusinessRuleException(
                    "A credit sale needs a customer. Attach one before charging it to an account.");

            await EnsureWithinCreditLimitAsync(db, creditCustomerId, owing, ct);
        }
        else if (paidTotal + 0.0001m < grandTotal)
        {
            throw new BusinessRuleException(
                $"Order is not fully paid. Total {grandTotal:0.00}, paid {paidTotal:0.00}.");
        }

        // All checks passed — flip status. Order.Close() also enforces these (defense in depth)
        // but its in-entity collection counts are zero, so we set the state directly via reflection
        // would be ugly; instead expose a simple method on Order that just changes status.
        if (request.OnCredit) order.MarkClosedOnCredit(); else order.MarkClosed();

        await DeductRecipeStockAsync(db, tenantId, order, ct);
        await FreeTableIfAssigned(db, order, ct);
        // Points are earned on what was paid for the bill, not on the note handed over.
        await AwardLoyaltyIfCustomerAttached(db, order, Math.Min(paidTotal, grandTotal), ct);
        var served = await MarkReadyTicketsServed(db, order, ct);

        await db.SaveChangesAsync(ct);

        if (served is { } tid)
            await kitchen.TicketChangedAsync(tenantId, order.BranchId, tid, ct);

        // Post the closed order to the general ledger (idempotent — safe to retry).
        await ledger.PostOrderClosedAsync(tenantId, order.Id, ct);

        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }

    /// <summary>
    /// Refuse a credit sale that would take the customer past the limit they were given.
    /// What they already owe is their opening balance plus unpaid credit sales, less what
    /// they've paid us — the same figure the Customer Receipts screen shows.
    /// </summary>
    private static async Task EnsureWithinCreditLimitAsync(
        IAppDbContext db, Guid customerId, decimal owing, CancellationToken ct)
    {
        var limit = await db.Set<Customer>().AsNoTracking()
            .Where(c => c.Id == customerId)
            .Select(c => EF.Property<decimal?>(c, "CreditLimitAmount"))
            .FirstOrDefaultAsync(ct);
        if (limit is not { } creditLimit || creditLimit <= 0) return;   // no limit set

        var outstanding = await CustomerOutstandingAsync(db, customerId, ct);
        if (outstanding + owing > creditLimit + 0.0001m)
        {
            throw new BusinessRuleException(
                $"This would put the customer at {outstanding + owing:0.00}, over their " +
                $"{creditLimit:0.00} credit limit. They currently owe {outstanding:0.00}.");
        }
    }

    /// <summary>
    /// What a customer owes right now: opening balance + unpaid credit sales − returns taken off
    /// the account − receipts.
    /// </summary>
    internal static async Task<decimal> CustomerOutstandingAsync(
        IAppDbContext db, Guid customerId, CancellationToken ct)
    {
        var opening = await db.Set<Customer>().AsNoTracking()
            .Where(c => c.Id == customerId)
            .Select(c => c.OpeningBalance.Amount)
            .FirstOrDefaultAsync(ct);

        var creditOrders = await db.Set<Order>().AsNoTracking()
            .Where(o => o.CustomerId == customerId && o.IsCreditSale)
            .Select(o => new { o.Id, o.GrandTotalAmount })
            .ToListAsync(ct);

        var orderIds = creditOrders.Select(o => o.Id).ToList();
        var paidByOrder = (await db.Set<Payment>().AsNoTracking()
                .Where(p => orderIds.Contains(p.OrderId))
                .Select(p => new { p.OrderId, p.Amount.Amount })
                .ToListAsync(ct))
            .GroupBy(p => p.OrderId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        var creditedByOrder = await CreditedByOrderAsync(db, orderIds, ct);

        var charged = creditOrders.Sum(o =>
            Math.Max(0, o.GrandTotalAmount - paidByOrder.GetValueOrDefault(o.Id)
                        - creditedByOrder.GetValueOrDefault(o.Id)));

        var received = await db.Set<ContactPayment>().AsNoTracking()
            .Where(cp => cp.ContactId == customerId && cp.Direction == ContactPaymentDirection.In)
            .Select(cp => cp.Amount.Amount)
            .ToListAsync(ct);

        return opening + charged - received.Sum();
    }

    /// <summary>Returns that came off the customer's account, per order.</summary>
    internal static async Task<Dictionary<Guid, decimal>> CreditedByOrderAsync(
        IAppDbContext db, IReadOnlyCollection<Guid> orderIds, CancellationToken ct) =>
        (await db.Set<Refund>().AsNoTracking()
            .Where(r => orderIds.Contains(r.OrderId) && r.AccountAmount > 0)
            .Select(r => new { r.OrderId, r.AccountAmount })
            .ToListAsync(ct))
        .GroupBy(r => r.OrderId)
        .ToDictionary(g => g.Key, g => g.Sum(x => x.AccountAmount));

    private static async Task DeductRecipeStockAsync(
        IAppDbContext db, Guid tenantId, Order order, CancellationToken ct)
    {
        var rawLines = await db.Set<OrderLine>().Where(l => l.OrderId == order.Id).ToListAsync(ct);
        // What each line's stock cost, gathered as it is taken off the shelf.
        var costByLine = new Dictionary<Guid, decimal>();

        // Expand combo lines into their component products. A combo's BasePrice already
        // covered the bundle, but the components are what actually leave the kitchen — so
        // they're what should deduct stock. Non-combo lines pass through unchanged.
        var (lines, comboComponentIds) = await ExpandCombosAsync(
            db, rawLines.Select(l => (l.Id, l.ProductId, l.Quantity)).ToList(), ct);

        var productIds = lines.Select(l => l.ProductId).Distinct().ToList();
        var recipes = await db.Set<Recipe>().AsNoTracking()
            .Where(r => r.IsActive && productIds.Contains(r.ProductId))
            .ToListAsync(ct);
        var recipeByProduct = recipes.ToDictionary(r => r.ProductId);

        var recipeIds = recipes.Select(r => r.Id).ToList();
        var ingredients = await db.Set<RecipeIngredient>().AsNoTracking()
            .Where(i => recipeIds.Contains(i.RecipeId))
            .ToListAsync(ct);
        var ingredientsByRecipe = ingredients
            .GroupBy(i => i.RecipeId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var unitIds = ingredients.Select(i => i.UnitId).Distinct().ToList();
        var ingredientProductIds = ingredients.Select(i => i.IngredientProductId).Distinct().ToList();
        var ingredientProducts = await db.Set<CloudRestaurent.Modules.Catalog.Domain.Product>().AsNoTracking()
            .Where(p => ingredientProductIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);
        var allUnitIds = unitIds
            .Concat(ingredientProducts.Values.Select(p => p.UnitId))
            .Distinct().ToList();
        var unitsById = await db.Set<Unit>().AsNoTracking()
            .Where(u => allUnitIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, ct);

        // Choices that use stock of their own: extra cheese, no cheese.
        var lineIds = rawLines.Select(l => l.Id).ToList();
        var choices = await db.Set<OrderLineModifier>().AsNoTracking()
            .Where(m => lineIds.Contains(m.OrderLineId) && m.IngredientProductId != null)
            .ToListAsync(ct);
        var choiceProductIds = choices.Select(c => c.IngredientProductId!.Value).Distinct().ToList();
        var choiceProducts = await db.Set<Product>().AsNoTracking()
            .Where(p => choiceProductIds.Contains(p.Id) && p.IsStockTracked).ToDictionaryAsync(p => p.Id, ct);
        var choiceUnitIds = choices.Select(c => c.IngredientUnitId!.Value)
            .Concat(choiceProducts.Values.Select(p => p.UnitId)).Distinct().ToList();
        var choiceUnits = await db.Set<Unit>().AsNoTracking()
            .Where(u => choiceUnitIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, ct);

        // Cost per product unit. An ingredient with no cost yet falls back to its list price,
        // as recipe costing does; something sold as it is doesn't, or it would show no profit.
        var costedIds = productIds.Concat(ingredientProductIds).Concat(choiceProductIds).Distinct().ToList();
        var prices = await db.Set<Product>().AsNoTracking()
            .Where(p => costedIds.Contains(p.Id))
            .Select(p => new { p.Id, Cost = EF.Property<decimal?>(p, "CostPriceAmount"), List = p.BasePrice.Amount })
            .ToDictionaryAsync(p => p.Id, ct);
        void AddCost(Guid lineId, Guid productId, decimal quantity, bool ingredient)
        {
            if (!prices.TryGetValue(productId, out var price)) return;
            var unitCost = price.Cost ?? (ingredient ? price.List : 0m);
            costByLine[lineId] = costByLine.GetValueOrDefault(lineId) + quantity * unitCost;
        }

        // One StockBalance instance per product for the whole order. A row created here
        // isn't visible to a later query until SaveChanges, so two lines consuming the
        // same product would otherwise each insert their own row for the same branch.
        var balancesByProduct = new Dictionary<Guid, StockBalance>();

        async Task<StockBalance> BalanceForAsync(Guid productId)
        {
            if (balancesByProduct.TryGetValue(productId, out var cached)) return cached;

            var balance = await db.Set<StockBalance>()
                .FirstOrDefaultAsync(b => b.BranchId == order.BranchId && b.ProductId == productId, ct);
            if (balance is null)
            {
                balance = new StockBalance(Guid.NewGuid(), tenantId, order.BranchId, productId);
                db.Set<StockBalance>().Add(balance);
            }

            balancesByProduct[productId] = balance;
            return balance;
        }

        // Anything not recipe-driven deducts itself, provided it's stock-tracked: a bottled
        // drink, a retail SKU, a combo component with no recipe. Without this the shelf and
        // the on-hand figure drift apart by one unit on every such sale.
        var directLines = lines
            .Where(l => !recipeByProduct.ContainsKey(l.ProductId))
            .ToList();
        if (directLines.Count > 0)
        {
            var directProductIds = directLines.Select(l => l.ProductId).Distinct().ToList();
            var directProducts = await db.Set<Product>().AsNoTracking()
                .Where(p => directProductIds.Contains(p.Id) && p.IsStockTracked)
                .ToDictionaryAsync(p => p.Id, ct);

            foreach (var line in directLines)
            {
                if (!directProducts.TryGetValue(line.ProductId, out var product)) continue;
                var totalDelta = -line.Quantity;
                var balance = await BalanceForAsync(product.Id);
                balance.Apply(totalDelta, DateTimeOffset.UtcNow);
                AddCost(line.LineId, product.Id, line.Quantity, ingredient: false);

                db.Set<StockMovement>().Add(new StockMovement(
                    Guid.NewGuid(), tenantId, order.BranchId, product.Id, product.UnitId,
                    StockMovementType.Sale, -line.Quantity, totalDelta,
                    reference: $"ORDER-{order.Id:N}"[..14],
                    notes: comboComponentIds.Contains(product.Id)
                        ? "Combo component consumption"
                        : "Sold item",
                    occurredAt: DateTimeOffset.UtcNow,
                    contactId: order.CustomerId));
            }
        }

        foreach (var line in lines)
        {
            if (!recipeByProduct.TryGetValue(line.ProductId, out var recipe)) continue;
            if (!ingredientsByRecipe.TryGetValue(recipe.Id, out var ingreds)) continue;

            // Divide ingredient qty by batch yield: a recipe that yields 4 portions and lists
            // 1kg flour means each portion costs 0.25kg. yield defaults to 1 (no scaling).
            var yield = recipe.BatchYield > 0 ? recipe.BatchYield : 1m;

            foreach (var ingred in ingreds)
            {
                if (!ingredientProducts.TryGetValue(ingred.IngredientProductId, out var product)) continue;
                if (!unitsById.TryGetValue(ingred.UnitId, out var fromUnit)) continue;
                if (!unitsById.TryGetValue(product.UnitId, out var prodUnit)) continue;

                // Recipe quantities are the *finished prepared* amount needed; if the
                // ingredient loses mass to prep/cook (yield < 100), more raw stock is
                // consumed per portion. Default yield 100 = no scaling.
                var yieldPct = ingred.YieldPercent > 0 ? ingred.YieldPercent : 100m;
                var yieldFactor = yieldPct / 100m;

                var perItemInProductUnit = ingred.Quantity * fromUnit.ConversionFactor / prodUnit.ConversionFactor / yield / yieldFactor;
                var totalDelta = -(perItemInProductUnit * line.Quantity);

                var balance = await BalanceForAsync(product.Id);
                balance.Apply(totalDelta, DateTimeOffset.UtcNow);
                AddCost(line.LineId, product.Id, -totalDelta, ingredient: true);

                db.Set<StockMovement>().Add(new StockMovement(
                    Guid.NewGuid(), tenantId, order.BranchId, product.Id, ingred.UnitId,
                    StockMovementType.Sale, -ingred.Quantity * line.Quantity, totalDelta,
                    reference: $"ORDER-{order.Id:N}"[..14],
                    notes: "Recipe consumption for sold item",
                    occurredAt: DateTimeOffset.UtcNow,
                    contactId: order.CustomerId));
            }
        }

        foreach (var choice in choices)
        {
            if (!choiceProducts.TryGetValue(choice.IngredientProductId!.Value, out var product)) continue;
            if (!choiceUnits.TryGetValue(choice.IngredientUnitId!.Value, out var from)) continue;
            if (!choiceUnits.TryGetValue(product.UnitId, out var to)) continue;

            var sold = rawLines.First(l => l.Id == choice.OrderLineId).Quantity;
            var entered = choice.IngredientQuantity!.Value * sold;
            var used = entered * from.ConversionFactor / to.ConversionFactor;

            (await BalanceForAsync(product.Id)).Apply(-used, DateTimeOffset.UtcNow);
            AddCost(choice.OrderLineId, product.Id, used, ingredient: true);
            db.Set<StockMovement>().Add(new StockMovement(
                Guid.NewGuid(), tenantId, order.BranchId, product.Id, from.Id,
                StockMovementType.Sale, -entered, -used,
                reference: $"ORDER-{order.Id:N}"[..14],
                notes: $"Option on sold item: {choice.Name}",
                occurredAt: DateTimeOffset.UtcNow,
                contactId: order.CustomerId));
        }

        foreach (var line in rawLines) line.SetCost(costByLine.GetValueOrDefault(line.Id));
    }

    /// <summary>
    /// Replace any line whose product is a Combo with one entry per component.
    /// Nested combos are rejected at component-set time, so a single pass is enough.
    /// Each component's quantity = combo's recipe-style component qty times the order
    /// line's qty. Returns both the expanded line list and the set of product IDs that
    /// arrived via combo-expansion — caller uses that set for the fallback stock pass
    /// (components without recipes still need to deduct, unlike normal menu items).
    /// </summary>
    private static async Task<(List<(Guid LineId, Guid ProductId, decimal Quantity)> Lines, HashSet<Guid> ComboComponentIds)>
        ExpandCombosAsync(
            IAppDbContext db,
            List<(Guid LineId, Guid ProductId, decimal Quantity)> rawLines,
            CancellationToken ct)
    {
        var productIds = rawLines.Select(l => l.ProductId).Distinct().ToList();
        var comboParents = await db.Set<Product>().AsNoTracking()
            .Where(p => productIds.Contains(p.Id) && p.Type == ProductType.Combo)
            .Select(p => p.Id)
            .ToListAsync(ct);

        if (comboParents.Count == 0) return (rawLines, new HashSet<Guid>());

        var components = await db.Set<ComboComponent>().AsNoTracking()
            .Where(c => comboParents.Contains(c.ParentProductId))
            .ToListAsync(ct);
        var byParent = components
            .GroupBy(c => c.ParentProductId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var expanded = new List<(Guid LineId, Guid ProductId, decimal Quantity)>(rawLines.Count);
        var componentIds = new HashSet<Guid>();
        foreach (var (lineId, productId, quantity) in rawLines)
        {
            if (byParent.TryGetValue(productId, out var parts))
            {
                foreach (var c in parts)
                {
                    expanded.Add((lineId, c.ComponentProductId, c.Quantity * quantity));
                    componentIds.Add(c.ComponentProductId);
                }
            }
            else
            {
                expanded.Add((lineId, productId, quantity));
            }
        }
        return (expanded, componentIds);
    }

    private static async Task FreeTableIfAssigned(IAppDbContext db, Order order, CancellationToken ct)
    {
        if (order.TableId is not { } tid) return;
        var table = await db.Set<RestaurantTable>().FirstOrDefaultAsync(t => t.Id == tid, ct);
        if (table is null) return;
        // Another party's ticket may still be open on this table.
        var stillInUse = await db.Set<Order>().AsNoTracking()
            .AnyAsync(o => o.TableId == tid && o.Id != order.Id && o.Status == OrderStatus.Open, ct);
        if (table.Status == TableStatus.Occupied && !stillInUse) table.SetStatus(TableStatus.Available);
    }

    private static async Task AwardLoyaltyIfCustomerAttached(
        IAppDbContext db, Order order, decimal paidTotal, CancellationToken ct)
    {
        if (order.CustomerId is not { } cid) return;
        var customer = await db.Set<Customer>().FirstOrDefaultAsync(c => c.Id == cid && c.IsActive, ct);
        if (customer is null) return;

        // Reward points settings live on BusinessSettings (per-tenant). Load and run the
        // shared calculator so the math matches UltimatePOS's behavior exactly.
        var settings = await db.Set<BusinessSettings>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == order.TenantId, ct);
        if (settings is null || !settings.RewardPointsEnabled) return;

        var pointsToEarn = RewardPointsCalculator.CalculateEarned(settings, order.GrandTotalAmount);
        if (pointsToEarn > 0)
        {
            customer.ApplyEarnedDelta(pointsToEarn);
            order.SetRewardPointsEarned(pointsToEarn);
        }
    }

    /// <summary>
    /// Paying the bill clears only what the kitchen has already finished. Where customers
    /// pay first (takeaway, counter service) the food is still to be made, so a ticket the
    /// kitchen has not marked ready stays on its screen.
    /// </summary>
    private static async Task<Guid?> MarkReadyTicketsServed(IAppDbContext db, Order order, CancellationToken ct)
    {
        var ready = await db.Set<KitchenTicket>()
            .Where(t => t.OrderId == order.Id && t.Status == KitchenTicketStatus.Ready).ToListAsync(ct);
        foreach (var t in ready) t.MarkServed();
        return ready.Count == 0 ? null : ready[0].Id;
    }
}
