using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Domain;
using CloudRestaurent.Modules.Sales.Application.Commands;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Refunds;

public sealed record RefundOrderCommand(
    Guid OrderId,
    decimal Amount,
    PaymentMethod Method,
    string? Reason,
    IReadOnlyList<RefundLineInput>? Lines) : IRequest<RefundDto>, IExclusiveCommand;

public sealed class RefundOrderValidator : AbstractValidator<RefundOrderCommand>
{
    public RefundOrderValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.Method).IsInEnum();
        RuleFor(x => x.Reason).MaximumLength(500);
    }
}

public sealed class RefundOrderHandler(
    IAppDbContext db,
    ITenantContext tenant,
    ICurrentUser user,
    ILedgerPoster ledger,
    IIdentityService identity)
    : IRequestHandler<RefundOrderCommand, RefundDto>
{
    public async Task<RefundDto> Handle(RefundOrderCommand request, CancellationToken ct)
    {
        var tenantId = tenant.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");
        var userId = user.UserId
            ?? throw new UnauthorizedException("No authenticated user.");

        var order = await db.Set<Order>().Include(o => o.Lines).Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);

        user.EnsureCanAccess(order.BranchId);
        if (order.Status != OrderStatus.Closed)
            throw new BusinessRuleException("Only closed orders can be refunded.");

        var alreadyRefunded = await db.Set<Refund>()
            .Where(r => r.OrderId == order.Id).SumAsync(r => (decimal?)r.Amount, ct) ?? 0;
        if (alreadyRefunded + request.Amount - order.GrandTotalAmount > 0.01m)
            throw new BusinessRuleException(
                $"Refund of {request.Amount:0.00} would exceed already-refunded {alreadyRefunded:0.00} of total {order.GrandTotalAmount:0.00}.");

        // Returning something that was never paid for must not pay cash out: it comes off what
        // the customer owes first. Only what they have already paid is handed back.
        var accountAmount = 0m;
        if (order.IsCreditSale && order.CustomerId is { } customerId)
        {
            var alreadyCredited = await db.Set<Refund>()
                .Where(r => r.OrderId == order.Id).SumAsync(r => (decimal?)r.AccountAmount, ct) ?? 0m;
            var soldOnAccount = order.GrandTotalAmount - order.Payments.Sum(p => p.Amount.Amount) - alreadyCredited;
            var owes = await CloseOrderHandler.CustomerOutstandingAsync(db, customerId, ct);
            accountAmount = Math.Max(0m, Math.Min(request.Amount, Math.Min(soldOnAccount, owes)));
        }

        var refund = new Refund(
            Guid.NewGuid(), tenantId, order.Id, order.BranchId, userId,
            request.Amount, order.Currency, request.Method, request.Reason, accountAmount);

        // Optional return-lines: create stock-back movements for restock=true lines.
        if (request.Lines is { Count: > 0 })
        {
            // Pull the canonical product unit for any line we restock — needed for StockMovement.
            var productIds = request.Lines.Select(rl =>
                order.Lines.First(l => l.Id == rl.OrderLineId).ProductId).Distinct().ToList();
            // A dish made to a recipe is never put back: its ingredients were used either way,
            // and the dish itself was never counted as stock.
            var madeToRecipe = await db.Set<CloudRestaurent.Modules.Catalog.Domain.Recipes.Recipe>().AsNoTracking()
                .Where(r => r.IsActive && productIds.Contains(r.ProductId)).Select(r => r.ProductId).ToListAsync(ct);
            // Only stock-tracked products get a movement. Restocking an untracked item
            // invents a StockBalance for something the system never counted.
            var productUnits = await db.Set<CloudRestaurent.Modules.Catalog.Domain.Product>().AsNoTracking()
                .Where(p => productIds.Contains(p.Id) && p.IsStockTracked && !madeToRecipe.Contains(p.Id))
                .Select(p => new { p.Id, p.UnitId })
                .ToDictionaryAsync(p => p.Id, p => p.UnitId, ct);

            // What earlier refunds already took back, so the same items can't be returned twice.
            var returned = (await (
                    from line in db.Set<RefundLine>().AsNoTracking()
                    join r in db.Set<Refund>().AsNoTracking() on line.RefundId equals r.Id
                    where r.OrderId == order.Id
                    select new { line.OrderLineId, line.Quantity }).ToListAsync(ct))
                .GroupBy(x => x.OrderLineId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

            foreach (var rl in request.Lines)
            {
                var orderLine = order.Lines.FirstOrDefault(l => l.Id == rl.OrderLineId)
                    ?? throw new BusinessRuleException($"OrderLine {rl.OrderLineId} not on this order.");
                var before = returned.GetValueOrDefault(orderLine.Id);
                if (rl.Quantity <= 0 || before + rl.Quantity > orderLine.Quantity)
                    throw new BusinessRuleException(before > 0
                        ? $"{orderLine.ProductName}: {before:0.##} of {orderLine.Quantity:0.##} already returned, so at most {orderLine.Quantity - before:0.##} more can be."
                        : "Return qty must be > 0 and ≤ original line qty.");
                returned[orderLine.Id] = before + rl.Quantity;

                var restock = productUnits.TryGetValue(orderLine.ProductId, out var unitId) && rl.Restock;
                refund.AddLine(orderLine.Id, orderLine.ProductId, rl.Quantity, restock);

                if (restock)
                {
                    var occurredAt = DateTimeOffset.UtcNow;
                    db.Set<StockMovement>().Add(new StockMovement(
                        Guid.NewGuid(), tenantId, order.BranchId, orderLine.ProductId,
                        unitId, StockMovementType.SaleReturn,
                        rl.Quantity, rl.Quantity,
                        $"Refund {order.OrderNumber}", $"Restocked from refund {refund.Id:N}",
                        occurredAt, order.CustomerId));

                    var balance = await db.Set<StockBalance>()
                        .FirstOrDefaultAsync(b =>
                            b.BranchId == order.BranchId && b.ProductId == orderLine.ProductId, ct);
                    if (balance is null)
                    {
                        balance = new StockBalance(Guid.NewGuid(), tenantId, order.BranchId, orderLine.ProductId);
                        db.Set<StockBalance>().Add(balance);
                    }
                    balance.Apply(rl.Quantity, occurredAt);
                }
            }
        }

        db.Set<Refund>().Add(refund);

        // Points follow the money: the share of the bill given back takes the same share of
        // the points it earned, and returns the same share of the points spent on it.
        if (order.CustomerId is { } memberId && order.GrandTotalAmount > 0
            && (order.RewardPointsEarned > 0 || order.RewardPointsRedeemed > 0)
            && await db.Set<Customer>().FirstOrDefaultAsync(c => c.Id == memberId, ct) is { } member)
        {
            // Worked out on the running total so several part-refunds add up exactly.
            int Share(int points) =>
                (int)Math.Round(points * Math.Min(1m, (alreadyRefunded + request.Amount) / order.GrandTotalAmount))
                - (int)Math.Round(points * Math.Min(1m, alreadyRefunded / order.GrandTotalAmount));
            if (Share(order.RewardPointsRedeemed) is > 0 and var back) member.ReverseRedemption(back);
            // Already spent points can't be taken back; the balance stops at zero.
            if (Math.Min(Share(order.RewardPointsEarned), member.TotalRewardPoints) is > 0 and var taken)
                member.ApplyEarnedDelta(-taken);
        }

        // Cash refund out of an open till → register-side Refund movement
        if (request.Method == PaymentMethod.Cash && refund.PaidOutAmount > 0)
        {
            var shift = await db.Set<CashRegisterShift>()
                .FirstOrDefaultAsync(s =>
                    s.Status == ShiftStatus.Open &&
                    s.OpenedByUserId == userId &&
                    s.BranchId == order.BranchId, ct);
            if (shift is not null)
                db.Set<CashRegisterShiftMovement>().Add(shift.RecordMovement(
                    ShiftMovementType.Refund, refund.PaidOutAmount, refund.Id, order.OrderNumber, request.Reason));
        }

        await db.SaveChangesAsync(ct);
        await ledger.PostRefundAsync(tenantId, refund.Id, ct);

        var users = await identity.ListUsersAsync(tenantId, includeInactive: true, ct);
        var byId = users.ToDictionary(u => u.Id, u => u.FullName);

        var lineDtos = await BuildLineDtos(db, refund.Id, ct);
        return new RefundDto(
            refund.Id, refund.OrderId, order.OrderNumber, refund.BranchId,
            refund.RefundedByUserId, byId.GetValueOrDefault(refund.RefundedByUserId, "—"),
            refund.Amount, refund.Currency,
            refund.Method, refund.Method.ToString(),
            refund.Reason, refund.RefundedAt, lineDtos, refund.AccountAmount);
    }

    internal static async Task<IReadOnlyList<RefundLineDto>> BuildLineDtos(
        IAppDbContext db, Guid refundId, CancellationToken ct)
    {
        var rows = await (
            from rl in db.Set<RefundLine>().AsNoTracking()
            where rl.RefundId == refundId
            join p in db.Set<CloudRestaurent.Modules.Catalog.Domain.Product>().AsNoTracking()
                on rl.ProductId equals p.Id into pj
            from p in pj.DefaultIfEmpty()
            select new { rl.Id, rl.OrderLineId, rl.ProductId, ProductName = p != null ? p.Name : "—", rl.Quantity, rl.Restock })
            .ToListAsync(ct);
        return rows.Select(r => new RefundLineDto(
            r.Id, r.OrderLineId, r.ProductId, r.ProductName, r.Quantity, r.Restock)).ToList();
    }
}
