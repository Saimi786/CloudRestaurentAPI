using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Sales.Application.Promotions;
using CloudRestaurent.Modules.Catalog.Domain.Modifiers;
using CloudRestaurent.Domain.Common;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using TaxRate = CloudRestaurent.Modules.Tax.Domain.TaxRate;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

public sealed record AddOrderLineCommand(
    Guid OrderId,
    Guid ProductId,
    decimal Quantity,
    string? Notes,
    IReadOnlyList<Guid> ModifierIds,
    /// <summary>
    /// For lines already agreed elsewhere: a sale rung up offline, an accepted online order,
    /// a quotation. Those are not refused because the item has since been marked sold out or
    /// its options changed.
    /// </summary>
    bool AlreadyAgreed = false) : IRequest<OrderDto>, IExclusiveCommand;

public sealed class AddOrderLineValidator : AbstractValidator<AddOrderLineCommand>
{
    public AddOrderLineValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.Quantity).GreaterThan(0);
        RuleFor(x => x.Notes).MaximumLength(500);
        RuleFor(x => x.ModifierIds).NotNull();
    }
}

public sealed class AddOrderLineHandler(
    IAppDbContext db, IPriceResolver priceResolver, PromotionRecomputer promotions,
    StockAvailabilityChecker stockCheck, ICurrentUser currentUser)
    : IRequestHandler<AddOrderLineCommand, OrderDto>
{
    public async Task<OrderDto> Handle(AddOrderLineCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);
        currentUser.EnsureCanAccess(order.BranchId);

        if (order.Status != OrderStatus.Open)
            throw new BusinessRuleException("Cannot add lines to a non-open order.");

        var product = await db.Set<Product>().AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == request.ProductId, ct)
            ?? throw new NotFoundException("Product", request.ProductId);

        if (!product.IsActive)
            throw new BusinessRuleException($"Product '{product.Name}' is inactive.");

        if (!product.IsAvailable && !request.AlreadyAgreed)
            throw new BusinessRuleException($"\"{product.Name}\" is marked as sold out.");

        // A product restricted to certain outlets must not be sellable at the others —
        // hiding it on the till is presentation, this is the rule.
        if (!product.IsAvailableAtAllBranches)
        {
            var soldHere = await db.Set<CloudRestaurent.Modules.Catalog.Domain.ProductBranch>()
                .AsNoTracking()
                .AnyAsync(pb => pb.ProductId == product.Id && pb.BranchId == order.BranchId, ct);
            if (!soldHere)
                throw new BusinessRuleException($"\"{product.Name}\" isn't sold at this branch.");
        }

        // Resolve price via the rule engine (branch, time and order-type aware)
        var resolved = await priceResolver.ResolveAsync(
            product.Id, order.BranchId, DateTime.Now, ct, (int)order.Type);

        if (resolved.Currency != order.Currency)
            throw new BusinessRuleException(
                $"Resolved price currency '{resolved.Currency}' does not match order currency '{order.Currency}'.");

        // Validate + snapshot any selected modifiers
        var lineId = Guid.NewGuid();
        var modifierIds = request.ModifierIds.Distinct().ToList();
        var modifiers = await db.Set<Modifier>().AsNoTracking()
            .Where(m => modifierIds.Contains(m.Id))
            .ToListAsync(ct);
        var missing = modifierIds.Except(modifiers.Select(m => m.Id)).ToList();
        if (missing.Count > 0)
            throw new NotFoundException("Modifier", string.Join(", ", missing));
        if (!request.AlreadyAgreed) await EnsureChoicesAllowedAsync(product, modifiers, ct);

        // Refuse the line when it would oversell a product whose owner switched
        // "allow selling below zero" off. Everything else stays sellable at any level.
        await stockCheck.EnsureCanSellAsync(order, product.Id, request.Quantity, ct,
            modifiers.Where(m => m.IngredientProductId is not null)
                .Select(m => (m.IngredientProductId!.Value, m.IngredientQuantity!.Value * request.Quantity, m.IngredientUnitId!.Value))
                .ToList());

        // Resolve the tax rate: non-taxable products → 0%; otherwise prefer the product's
        // explicit TaxRateId, then fall back to the tenant's default rate.
        Guid? appliedRateId = null;
        decimal appliedPercentage = 0m;
        if (product.IsTaxable)
        {
            TaxRate? rate = null;
            if (product.TaxRateId is { } pid)
                rate = await db.Set<TaxRate>().AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == pid && t.IsActive, ct);

            rate ??= await db.Set<TaxRate>().AsNoTracking()
                .FirstOrDefaultAsync(t => t.IsDefault && t.IsActive, ct);

            if (rate is not null)
            {
                appliedRateId = rate.Id;
                appliedPercentage = rate.Percentage;
            }
        }

        var modifiersTotal = modifiers.Sum(m => m.PriceAdjustment.Amount);

        var line = new OrderLine(
            lineId, order.Id,
            product.Id, product.Sku ?? "", product.Name,
            request.Quantity,
            new Money(resolved.Amount, resolved.Currency),
            string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes!.Trim());

        line.SnapshotTotals(modifiersTotal, appliedRateId, appliedPercentage);

        db.Set<OrderLine>().Add(line);

        foreach (var m in modifiers)
            db.Set<OrderLineModifier>().Add(new OrderLineModifier(
                Guid.NewGuid(), line.Id, m.Id, m.Name, m.PriceAdjustment,
                m.IngredientProductId, m.IngredientQuantity, m.IngredientUnitId));

        await db.SaveChangesAsync(ct);

        // Recompute order totals from the full set of persisted lines.
        var allLines = await db.Set<OrderLine>().AsNoTracking()
            .Where(l => l.OrderId == order.Id)
            .ToListAsync(ct);
        order.RecomputeTotals(allLines);

        // Mix & Match: re-evaluate active promotions against the new cart composition.
        // RecomputeTotals already cleared promotion via implicit zero — this rebuilds it.
        await promotions.RecomputeAsync(order, DateTime.Now, ct);
        await db.SaveChangesAsync(ct);

        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }

    /// <summary>The same limits the till's picker applies, for callers that skip the picker.</summary>
    private async Task EnsureChoicesAllowedAsync(Product product, List<Modifier> chosen, CancellationToken ct)
    {
        var groups = await (
            from link in db.Set<ProductModifierGroup>().AsNoTracking()
            join g in db.Set<ModifierGroup>().AsNoTracking() on link.ModifierGroupId equals g.Id
            where link.ProductId == product.Id && g.IsActive
            select g).ToListAsync(ct);

        var stray = chosen.FirstOrDefault(m => groups.All(g => g.Id != m.ModifierGroupId));
        if (stray is not null)
            throw new BusinessRuleException($"\"{stray.Name}\" isn't an option for \"{product.Name}\".");

        foreach (var g in groups)
        {
            var count = chosen.Count(m => m.ModifierGroupId == g.Id);
            var least = Math.Max(g.MinSelect, g.IsRequired ? 1 : 0);
            if (count < least)
                throw new BusinessRuleException($"\"{product.Name}\" needs at least {least} from {g.Name}.");
            if (count > g.MaxSelect)
                throw new BusinessRuleException($"\"{product.Name}\" can have at most {g.MaxSelect} from {g.Name}.");
        }
    }
}
