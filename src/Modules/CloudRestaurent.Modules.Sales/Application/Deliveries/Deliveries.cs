using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Deliveries;

public sealed record DeliveryDto(
    Guid Id,
    Guid OrderId,
    string? OrderNumber,
    OrderStatus OrderStatus,
    string OrderStatusName,
    Guid BranchId,
    string? CustomerName,
    string Address,
    string? ContactName,
    string? ContactPhone,
    string? Notes,
    DeliveryStatus Status,
    string StatusName,
    Guid? RiderId,
    string? RiderName,
    string Currency,
    decimal OrderTotal,
    /// <summary>What the rider must collect at the door: the order total not yet paid.</summary>
    decimal AmountToCollect,
    DateTimeOffset OrderedAt,
    DateTimeOffset? AssignedAt,
    DateTimeOffset? PickedUpAt,
    DateTimeOffset? DeliveredAt,
    string? FailureReason);

// ---- Queries ----

/// <summary>
/// Deliveries for the dispatch board. <paramref name="RiderId"/> narrows it to one rider's
/// run, which is also what the rider's own view asks for.
/// </summary>
public sealed record GetDeliveriesQuery(
    Guid? BranchId = null, bool ActiveOnly = true, Guid? RiderId = null, int Limit = 200)
    : IRequest<IReadOnlyList<DeliveryDto>>;

public sealed class GetDeliveriesHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetDeliveriesQuery, IReadOnlyList<DeliveryDto>>
{
    public async Task<IReadOnlyList<DeliveryDto>> Handle(GetDeliveriesQuery request, CancellationToken ct)
    {
        var query = db.Set<Delivery>().AsNoTracking();
        if (request.BranchId is { } b)
        {
            currentUser.EnsureCanAccess(b);
            query = query.Where(d => d.BranchId == b);
        }
        else if (!currentUser.CanAccessAllBranches)
        {
            var allowed = currentUser.BranchIds;
            query = query.Where(d => allowed.Contains(d.BranchId));
        }
        if (request.RiderId is { } rider) query = query.Where(d => d.RiderId == rider);
        if (request.ActiveOnly)
            query = query.Where(d => d.Status == DeliveryStatus.Pending
                                  || d.Status == DeliveryStatus.Assigned
                                  || d.Status == DeliveryStatus.OutForDelivery)
                // A voided order is going nowhere; it must not sit on the board waiting for a rider.
                .Where(d => !db.Set<Order>().Any(o => o.Id == d.OrderId && o.Status == OrderStatus.Voided));

        var limit = Math.Clamp(request.Limit, 1, 500);
        var ids = await query.OrderByDescending(d => d.CreatedAt).Take(limit).Select(d => d.Id).ToListAsync(ct);
        return await DeliveryReader.LoadAsync(db, ids, ct);
    }
}

// ---- Set the address on an order ----

/// <summary>Record (or correct) where a delivery order is going. Creates the delivery on first use.</summary>
public sealed record SetOrderDeliveryCommand(
    Guid OrderId, string Address, string? ContactName, string? ContactPhone, string? Notes)
    : IRequest<OrderDto>;

public sealed class SetOrderDeliveryValidator : AbstractValidator<SetOrderDeliveryCommand>
{
    public SetOrderDeliveryValidator()
    {
        RuleFor(x => x.OrderId).NotEmpty();
        RuleFor(x => x.Address).NotEmpty().MaximumLength(500);
        RuleFor(x => x.ContactName).MaximumLength(200);
        RuleFor(x => x.ContactPhone).MaximumLength(30);
        RuleFor(x => x.Notes).MaximumLength(500);
    }
}

public sealed class SetOrderDeliveryHandler(
    IAppDbContext db, ICurrentUser currentUser, ITenantContext tenantContext)
    : IRequestHandler<SetOrderDeliveryCommand, OrderDto>
{
    public async Task<OrderDto> Handle(SetOrderDeliveryCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);
        currentUser.EnsureCanAccess(order.BranchId);

        if (order.Type != OrderType.Delivery)
            throw new BusinessRuleException("Only a delivery order has a delivery address.");
        if (order.Status == OrderStatus.Voided)
            throw new BusinessRuleException("This order was voided.");

        var delivery = await db.Set<Delivery>().FirstOrDefaultAsync(d => d.OrderId == order.Id, ct);
        if (delivery is null)
        {
            delivery = new Delivery(Guid.NewGuid(), tenantId, order.Id, order.BranchId);
            db.Set<Delivery>().Add(delivery);
        }

        try { delivery.SetDetails(request.Address, request.ContactName, request.ContactPhone, request.Notes); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}

// ---- Assign a rider ----

public sealed record AssignDeliveryRiderCommand(Guid DeliveryId, Guid? RiderId, string RiderRole)
    : IRequest<DeliveryDto>;

public sealed class AssignDeliveryRiderHandler(
    IAppDbContext db, ICurrentUser currentUser, ITenantContext tenantContext, IIdentityService identity)
    : IRequestHandler<AssignDeliveryRiderCommand, DeliveryDto>
{
    public async Task<DeliveryDto> Handle(AssignDeliveryRiderCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        var delivery = await db.Set<Delivery>().FirstOrDefaultAsync(d => d.Id == request.DeliveryId, ct)
            ?? throw new NotFoundException("Delivery", request.DeliveryId);
        currentUser.EnsureCanAccess(delivery.BranchId);

        string? name = null;
        if (request.RiderId is { } riderId)
        {
            var user = await identity.GetUserAsync(riderId, tenantId, ct)
                ?? throw new NotFoundException("User", riderId);
            if (!user.IsActive)
                throw new BusinessRuleException($"{user.FullName} is deactivated.");
            if (!user.Roles.Contains(request.RiderRole))
                throw new BusinessRuleException($"{user.FullName} is not a rider.");
            if (user.BranchIds.Count > 0 && !user.BranchIds.Contains(delivery.BranchId))
                throw new BusinessRuleException($"{user.FullName} doesn't work at this branch.");
            name = user.FullName;
        }

        try { delivery.AssignRider(request.RiderId, name); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return (await DeliveryReader.LoadAsync(db, [delivery.Id], ct))[0];
    }
}

// ---- Progress ----

public enum DeliveryAction { PickUp, Delivered, Failed, Retry }

/// <summary>
/// Move a delivery along. <paramref name="OwnOnly"/> is set for a caller who is only a
/// rider: they may progress the deliveries given to them and nobody else's.
/// </summary>
public sealed record ChangeDeliveryStatusCommand(
    Guid DeliveryId, DeliveryAction Action, string? Reason, bool OwnOnly) : IRequest<DeliveryDto>;

public sealed class ChangeDeliveryStatusValidator : AbstractValidator<ChangeDeliveryStatusCommand>
{
    public ChangeDeliveryStatusValidator()
    {
        RuleFor(x => x.DeliveryId).NotEmpty();
        RuleFor(x => x.Reason).MaximumLength(300);
    }
}

public sealed class ChangeDeliveryStatusHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<ChangeDeliveryStatusCommand, DeliveryDto>
{
    public async Task<DeliveryDto> Handle(ChangeDeliveryStatusCommand request, CancellationToken ct)
    {
        var delivery = await db.Set<Delivery>().FirstOrDefaultAsync(d => d.Id == request.DeliveryId, ct)
            ?? throw new NotFoundException("Delivery", request.DeliveryId);

        if (request.OwnOnly)
        {
            if (delivery.RiderId is null || delivery.RiderId != currentUser.UserId)
                throw new ForbiddenException("That delivery isn't assigned to you.");
            if (request.Action == DeliveryAction.Retry)
                throw new ForbiddenException("Only a dispatcher can put a delivery back in the queue.");
        }
        else
        {
            currentUser.EnsureCanAccess(delivery.BranchId);
        }

        try
        {
            switch (request.Action)
            {
                case DeliveryAction.PickUp:    delivery.PickUp(); break;
                case DeliveryAction.Delivered: delivery.MarkDelivered(); break;
                case DeliveryAction.Failed:    delivery.MarkFailed(request.Reason); break;
                case DeliveryAction.Retry:     delivery.Retry(); break;
            }
        }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return (await DeliveryReader.LoadAsync(db, [delivery.Id], ct))[0];
    }
}

// ---- Shared read ----

internal static class DeliveryReader
{
    public static async Task<IReadOnlyList<DeliveryDto>> LoadAsync(
        IAppDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];

        var rows = await (
            from d in db.Set<Delivery>().AsNoTracking()
            join o in db.Set<Order>().AsNoTracking() on d.OrderId equals o.Id
            join c in db.Set<Customer>().AsNoTracking() on o.CustomerId equals c.Id into cs
            from c in cs.DefaultIfEmpty()
            where ids.Contains(d.Id)
            select new
            {
                d,
                o.OrderNumber, OrderStatus = o.Status, o.Currency, o.GrandTotalAmount, o.OpenedAt,
                CustomerName = c != null ? c.FullName : null
            }).ToListAsync(ct);

        var orderIds = rows.Select(r => r.d.OrderId).ToList();
        var paid = (await db.Set<Payment>().AsNoTracking()
                .Where(p => orderIds.Contains(p.OrderId))
                .Select(p => new { p.OrderId, Amount = p.Amount.Amount })
                .ToListAsync(ct))
            .GroupBy(p => p.OrderId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        return rows
            // Oldest waiting first: that is the one to send next.
            .OrderBy(r => r.d.Status).ThenBy(r => r.OpenedAt)
            .Select(r => new DeliveryDto(
                r.d.Id, r.d.OrderId, r.OrderNumber, r.OrderStatus, r.OrderStatus.ToString(),
                r.d.BranchId, r.CustomerName,
                r.d.Address, r.d.ContactName, r.d.ContactPhone, r.d.Notes,
                r.d.Status, r.d.Status.ToString(),
                r.d.RiderId, r.d.RiderName,
                r.Currency, r.GrandTotalAmount,
                Math.Max(0, r.GrandTotalAmount - paid.GetValueOrDefault(r.d.OrderId)),
                r.OpenedAt, r.d.AssignedAt, r.d.PickedUpAt, r.d.DeliveredAt, r.d.FailureReason))
            .ToList();
    }
}
