using CloudRestaurent.Modules.Sales.Application.Kitchen.Common;
using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Sales.Application.Promotions;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

/// <summary>
/// Change the quantity on an existing order line.
///
/// The till had no way to do this — a cashier correcting "2" to "3" had to delete the line
/// and ring it again, losing its modifiers and any price override with it.
/// </summary>
public sealed record SetOrderLineQuantityCommand(Guid OrderId, Guid LineId, decimal Quantity)
    : IRequest<OrderDto>, IExclusiveCommand;

public sealed class SetOrderLineQuantityValidator : AbstractValidator<SetOrderLineQuantityCommand>
{
    public SetOrderLineQuantityValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
        RuleFor(x => x.LineId).NotEmpty();
        RuleFor(x => x.Quantity)
            .GreaterThan(0).WithMessage("Quantity must be greater than zero — remove the line instead.");
    }
}

public sealed class SetOrderLineQuantityHandler(
    IAppDbContext db,
    ICurrentUser currentUser,
    PromotionRecomputer promotions,
    StockAvailabilityChecker stockChecker)
    : IRequestHandler<SetOrderLineQuantityCommand, OrderDto>
{
    public async Task<OrderDto> Handle(SetOrderLineQuantityCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);

        if (order.Status != OrderStatus.Open)
            throw new BusinessRuleException("Cannot change quantities on a non-open order.");

        currentUser.EnsureCanAccess(order.BranchId);

        var line = await db.Set<OrderLine>().FirstOrDefaultAsync(
            l => l.Id == request.LineId && l.OrderId == order.Id, ct)
            ?? throw new NotFoundException("OrderLine", request.LineId);

        // Only the increase needs checking; reducing a line can never oversell. The delta
        // is what's new on the order, since the line's current quantity is already counted
        // among the committed lines.
        var delta = request.Quantity - line.Quantity;
        if (delta > 0)
            await stockChecker.EnsureCanSellAsync(order, line.ProductId, delta, ct);

        line.SetQuantity(request.Quantity);

        // Re-snapshot from the modifiers already on the line so receipt math stays consistent.
        var modifiersTotal = await db.Set<OrderLineModifier>().AsNoTracking()
            .Where(m => m.OrderLineId == line.Id)
            .Select(m => m.PriceAdjustment.Amount)
            .SumAsync(ct);
        line.SnapshotTotals(modifiersTotal, line.TaxRateId, line.TaxRatePercentage);

        await db.SaveChangesAsync(ct);

        var allLines = await db.Set<OrderLine>().AsNoTracking()
            .Where(l => l.OrderId == order.Id)
            .ToListAsync(ct);
        order.RecomputeTotals(allLines);
        await promotions.RecomputeAsync(order, DateTime.Now, ct);
        await db.SaveChangesAsync(ct);

        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}

/// <summary>
/// Empty the cart without voiding the order — the customer changed their mind about
/// everything, but the ticket (its table, its customer) is still the one being served.
/// </summary>
public sealed record ClearOrderLinesCommand(Guid OrderId) : IRequest<OrderDto>, IExclusiveCommand;

public sealed class ClearOrderLinesHandler(
    IAppDbContext db, ICurrentUser currentUser, PromotionRecomputer promotions, KitchenDispatcher kitchen)
    : IRequestHandler<ClearOrderLinesCommand, OrderDto>
{
    public async Task<OrderDto> Handle(ClearOrderLinesCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);

        if (order.Status != OrderStatus.Open)
            throw new BusinessRuleException("Cannot modify a non-open order.");

        currentUser.EnsureCanAccess(order.BranchId);

        var lines = await db.Set<OrderLine>().Where(l => l.OrderId == order.Id).ToListAsync(ct);
        if (lines.Count > 0)
        {
            var cancel = await kitchen.CancelAsync(order, lines, ct);

            // Cascade delete pulls the child modifiers along.
            db.Set<OrderLine>().RemoveRange(lines);
            await db.SaveChangesAsync(ct);
            await kitchen.NotifyAsync(cancel, ct);
        }

        order.RecomputeTotals([]);
        await promotions.RecomputeAsync(order, DateTime.Now, ct);
        await db.SaveChangesAsync(ct);

        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}
