using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

/// <summary>
/// Set an open ticket aside so the till can serve the next customer. The ticket stays
/// Open — holding is a marker on it, not a status — so everything that already works on
/// open tickets (adding lines, paying, the table staying occupied) is untouched.
/// </summary>
public sealed record HoldOrderCommand(Guid OrderId, string? Note) : IRequest<OrderDto>, IExclusiveCommand;

public sealed class HoldOrderValidator : AbstractValidator<HoldOrderCommand>
{
    public HoldOrderValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
        RuleFor(x => x.Note).MaximumLength(200);
    }
}

public sealed class HoldOrderHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<HoldOrderCommand, OrderDto>
{
    public async Task<OrderDto> Handle(HoldOrderCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);
        currentUser.EnsureCanAccess(order.BranchId);

        try { order.Hold(request.Note); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}

/// <summary>Bring a held ticket back onto the till, clearing the hold and its note.</summary>
public sealed record ResumeOrderCommand(Guid OrderId) : IRequest<OrderDto>, IExclusiveCommand;

public sealed class ResumeOrderHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<ResumeOrderCommand, OrderDto>
{
    public async Task<OrderDto> Handle(ResumeOrderCommand request, CancellationToken ct)
    {
        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);
        currentUser.EnsureCanAccess(order.BranchId);

        try { order.Resume(); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}
