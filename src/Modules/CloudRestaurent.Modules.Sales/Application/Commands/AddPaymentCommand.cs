using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Domain.Common;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

public sealed record AddPaymentCommand(
    Guid OrderId,
    PaymentMethod Method,
    decimal Amount,
    string? Reference) : IRequest<OrderDto>, IExclusiveCommand;

public sealed class AddPaymentValidator : AbstractValidator<AddPaymentCommand>
{
    public AddPaymentValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
        RuleFor(x => x.Method).IsInEnum();
        RuleFor(x => x.Amount).GreaterThan(0);
        RuleFor(x => x.Reference).MaximumLength(100);
    }
}

public sealed class AddPaymentHandler(IAppDbContext db, ICurrentUser user)
    : IRequestHandler<AddPaymentCommand, OrderDto>
{
    public async Task<OrderDto> Handle(AddPaymentCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);

        if (order.Status != OrderStatus.Open)
            throw new BusinessRuleException("Cannot add payment to a non-open order.");

        user.EnsureCanAccess(order.BranchId);

        var paidBefore = await db.Set<Payment>().AsNoTracking()
            .Where(p => p.OrderId == order.Id)
            .SumAsync(p => (decimal?)p.Amount.Amount, ct) ?? 0m;
        var owing = Math.Max(0m, order.GrandTotalAmount - paidBefore);

        // Only cash can be over-tendered: the difference goes back as change. A card or
        // transfer for more than the bill is a keying mistake.
        if (request.Method != PaymentMethod.Cash && request.Amount > owing + 0.0001m)
            throw new BusinessRuleException(
                $"Only {owing:0.00} is owing on this order; a {request.Method} payment cannot be for more than that.");

        var shift = user.UserId is not { } userId ? null : await db.Set<CashRegisterShift>()
            .FirstOrDefaultAsync(s =>
                s.Status == ShiftStatus.Open &&
                s.OpenedByUserId == userId &&
                s.BranchId == order.BranchId, ct);

        var paymentId = Guid.NewGuid();
        db.Set<Payment>().Add(new Payment(
            paymentId, order.Id, request.Method,
            new Money(request.Amount, order.Currency),
            string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim(),
            DateTimeOffset.UtcNow, shift?.Id));

        // If this user has an open shift on a register at this branch, record a Sale movement
        // so the till's expected balance reflects the cash collected. Cash-only — card/wallet
        // don't touch the cash drawer.
        if (request.Method == PaymentMethod.Cash)
        {
            // The drawer keeps what was owed, not what was handed over: the rest left it
            // again as change.
            var kept = Math.Min(request.Amount, owing);
            if (shift is not null && kept > 0)
                db.Set<CashRegisterShiftMovement>().Add(shift.RecordMovement(
                    ShiftMovementType.Sale, kept, paymentId,
                    order.OrderNumber, $"Order {order.OrderNumber ?? order.Id.ToString()}"));
        }

        await db.SaveChangesAsync(ct);
        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}
