using CloudRestaurent.Modules.Sales.Application.Kitchen.Common;
using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

public sealed record VoidOrderCommand(Guid OrderId) : IRequest<OrderDto>, IExclusiveCommand;

public sealed class VoidOrderHandler(IAppDbContext db, KitchenDispatcher kitchen, ICurrentUser currentUser) : IRequestHandler<VoidOrderCommand, OrderDto>
{
    public async Task<OrderDto> Handle(VoidOrderCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);

        currentUser.EnsureCanAccess(order.BranchId);
        try { order.Void(); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        // Points spent on an order that never happened go back.
        if (order.RewardPointsRedeemed > 0 && order.CustomerId is { } customerId)
            (await db.Set<Customer>().FirstOrDefaultAsync(c => c.Id == customerId, ct))
                ?.ReverseRedemption(order.RewardPointsRedeemed);

        // Free table if assigned
        if (order.TableId is { } tid)
        {
            var table = await db.Set<RestaurantTable>().FirstOrDefaultAsync(t => t.Id == tid, ct);
            var stillInUse = await db.Set<Order>().AsNoTracking()
                .AnyAsync(o => o.TableId == tid && o.Id != order.Id && o.Status == OrderStatus.Open, ct);
            if (table?.Status == TableStatus.Occupied && !stillInUse) table.SetStatus(TableStatus.Available);
        }

        // Cash already taken for this order goes back to the customer, so it has to come
        // back out of the drawer it went into — otherwise the shift expects money that
        // isn't there. Only drawers still open are touched: a closed shift was counted
        // and signed off with that cash in it.
        var paymentIds = await db.Set<Payment>().AsNoTracking()
            .Where(p => p.OrderId == order.Id && p.Method == PaymentMethod.Cash)
            .Select(p => p.Id).ToListAsync(ct);
        if (paymentIds.Count > 0)
        {
            var taken = await (
                from m in db.Set<CashRegisterShiftMovement>().AsNoTracking()
                where m.Type == ShiftMovementType.Sale && m.SourceId != null && paymentIds.Contains(m.SourceId.Value)
                group m by m.ShiftId into g
                select new { ShiftId = g.Key, Amount = g.Sum(x => x.Amount) }).ToListAsync(ct);

            foreach (var t in taken)
            {
                var shift = await db.Set<CashRegisterShift>()
                    .FirstOrDefaultAsync(s => s.Id == t.ShiftId && s.Status == ShiftStatus.Open, ct);
                if (shift is null) continue;
                db.Set<CashRegisterShiftMovement>().Add(shift.RecordMovement(
                    ShiftMovementType.Refund, t.Amount, order.Id, order.OrderNumber,
                    $"Order {order.OrderNumber ?? order.Id.ToString()} voided"));
            }
        }

        // Whatever the kitchen was still making comes off its screens, and it gets one
        // ticket saying what to stop.
        var sentLines = await db.Set<OrderLine>().AsNoTracking().Where(l => l.OrderId == order.Id).ToListAsync(ct);
        var withdrawn = await kitchen.WithdrawAsync(order.Id, ct);
        var cancel = await kitchen.CancelAsync(order, sentLines, ct);

        await db.SaveChangesAsync(ct);
        await kitchen.NotifyAsync(cancel ?? withdrawn.FirstOrDefault(), ct);
        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}
