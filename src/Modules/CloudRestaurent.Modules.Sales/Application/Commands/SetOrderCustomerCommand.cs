using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

/// <summary>
/// Attach a customer to an open ticket, or clear it back to a walk-in.
///
/// The customer could previously only be set when the order was opened, so a cashier who
/// asked for the phone number after ringing items up had no way to record it.
/// </summary>
public sealed record SetOrderCustomerCommand(Guid OrderId, Guid? CustomerId) : IRequest<OrderDto>;

public sealed class SetOrderCustomerHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<SetOrderCustomerCommand, OrderDto>
{
    public async Task<OrderDto> Handle(SetOrderCustomerCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);

        if (order.Status != OrderStatus.Open)
            throw new BusinessRuleException("Cannot change the customer on a non-open order.");

        currentUser.EnsureCanAccess(order.BranchId);

        if (request.CustomerId is { } customerId)
        {
            var exists = await db.Set<Customer>().AnyAsync(
                c => c.Id == customerId && c.IsActive, ct);
            if (!exists) throw new NotFoundException("Contact", customerId);
        }

        order.SetCustomer(request.CustomerId);
        await db.SaveChangesAsync(ct);

        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}
