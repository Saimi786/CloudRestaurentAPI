using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Modules.Sales.Application.Commands;
using CloudRestaurent.Modules.Sales.Application.Deliveries;
using CloudRestaurent.Modules.Sales.Application.Kitchen.Common;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.OnlineOrdering;

// The staff side of guest ordering: see what came in, accept it into a real order or
// turn it down, and switch the whole thing on or off.

public sealed record OnlineOrderRequestLineDto(
    Guid ProductId, string ProductName, decimal Quantity, decimal UnitPrice, string? Notes);

public sealed record OnlineOrderRequestDto(
    Guid Id, Guid BranchId, string? TableCode, OrderType Type, string TypeName,
    string GuestName, string? Phone, string? Address, string? Notes,
    string Currency, decimal EstimatedTotal,
    OnlineOrderRequestStatus Status, string StatusName,
    Guid? OrderId, string? OrderNumber, string? RejectionReason,
    DateTimeOffset CreatedAt, DateTimeOffset? DecidedAt,
    IReadOnlyList<OnlineOrderRequestLineDto> Lines);

public sealed record GetOnlineOrderRequestsQuery(Guid? BranchId, bool PendingOnly = true)
    : IRequest<IReadOnlyList<OnlineOrderRequestDto>>;

public sealed class GetOnlineOrderRequestsHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetOnlineOrderRequestsQuery, IReadOnlyList<OnlineOrderRequestDto>>
{
    public async Task<IReadOnlyList<OnlineOrderRequestDto>> Handle(
        GetOnlineOrderRequestsQuery request, CancellationToken ct)
    {
        var query = db.Set<OnlineOrderRequest>().AsNoTracking();
        if (request.BranchId is { } b)
        {
            currentUser.EnsureCanAccess(b);
            query = query.Where(r => r.BranchId == b);
        }
        else if (!currentUser.CanAccessAllBranches)
        {
            var allowed = currentUser.BranchIds;
            query = query.Where(r => allowed.Contains(r.BranchId));
        }
        if (request.PendingOnly) query = query.Where(r => r.Status == OnlineOrderRequestStatus.Pending);

        // Pending: oldest first, they have waited longest. History: newest first.
        var rows = request.PendingOnly
            ? await query.OrderBy(r => r.CreatedAt).Take(200).ToListAsync(ct)
            : await query.OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync(ct);
        return await OnlineOrderRequestReader.ToDtosAsync(db, rows, ct);
    }
}

/// <summary>
/// Turn a guest's request into a real order. Built through the ordinary order commands,
/// so it is priced, stock-checked and sent to the kitchen exactly as if staff had rung it
/// up. A dine-in request for a table that already has an open ticket joins that ticket.
/// </summary>
public sealed record AcceptOnlineOrderCommand(Guid Id) : IRequest<OnlineOrderRequestDto>, IExclusiveCommand;

public sealed class AcceptOnlineOrderHandler(
    IAppDbContext db, ICurrentUser currentUser, ISender sender, KitchenDispatcher kitchen)
    : IRequestHandler<AcceptOnlineOrderCommand, OnlineOrderRequestDto>
{
    public async Task<OnlineOrderRequestDto> Handle(AcceptOnlineOrderCommand request, CancellationToken ct)
    {
        var entity = await db.Set<OnlineOrderRequest>().FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            ?? throw new NotFoundException("Order request", request.Id);
        currentUser.EnsureCanAccess(entity.BranchId);
        if (entity.Status != OnlineOrderRequestStatus.Pending)
            throw new BusinessRuleException($"This request was already {entity.Status.ToString().ToLowerInvariant()}.");

        var lines = await db.Set<OnlineOrderRequestLine>().AsNoTracking()
            .Where(l => l.RequestId == entity.Id).OrderBy(l => l.SortOrder).ToListAsync(ct);

        await using var tx = await db.BeginTransactionAsync(ct);

        Guid? orderId = null;
        string? orderNumber = null;
        if (entity.TableId is { } tableId)
        {
            // Only a ticket opened today counts as "the table's ticket": an old one left
            // open by mistake must not swallow a new party's food.
            var since = DateTimeOffset.UtcNow.AddHours(-12);
            var open = await db.Set<Order>().AsNoTracking()
                .Where(o => o.TableId == tableId && o.Status == OrderStatus.Open && o.OpenedAt >= since)
                .OrderByDescending(o => o.OpenedAt)
                .Select(o => new { o.Id, o.OrderNumber })
                .FirstOrDefaultAsync(ct);
            orderId = open?.Id;
            orderNumber = open?.OrderNumber;
        }

        if (orderId is null)
        {
            var who = string.IsNullOrEmpty(entity.Phone) ? entity.GuestName : $"{entity.GuestName}, {entity.Phone}";
            var note = string.IsNullOrEmpty(entity.Notes) ? $"Online order — {who}" : $"Online order — {who}. {entity.Notes}";
            var order = await sender.Send(new OpenOrderCommand(
                entity.BranchId, entity.TableId, null, entity.Type,
                note.Length > 500 ? note[..500] : note, ShareTable: true), ct);
            orderId = order.Id;
            orderNumber = order.OrderNumber;
        }

        foreach (var line in lines)
            await sender.Send(new AddOrderLineCommand(orderId.Value, line.ProductId, line.Quantity, line.Notes, [], AlreadyAgreed: true), ct);

        if (entity.Type == OrderType.Delivery && !string.IsNullOrEmpty(entity.Address))
            await sender.Send(new SetOrderDeliveryCommand(
                orderId.Value, entity.Address, entity.GuestName, entity.Phone, entity.Notes), ct);

        // Accepting is the go-ahead to cook: the kitchen's screen gets it now, and the next
        // till to ask for this order's slips prints it.
        var accepted = await db.Set<Order>().FirstAsync(o => o.Id == orderId.Value, ct);
        var orderLines = await db.Set<OrderLine>().Where(l => l.OrderId == accepted.Id).ToListAsync(ct);
        var ticket = await kitchen.FireAsync(accepted, orderLines, ct);

        entity.Accept(orderId.Value, orderNumber);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        await kitchen.NotifyAsync(ticket, ct);

        return (await OnlineOrderRequestReader.ToDtosAsync(db, [entity], ct))[0];
    }
}

public sealed record RejectOnlineOrderCommand(Guid Id, string? Reason) : IRequest<OnlineOrderRequestDto>, IExclusiveCommand;

public sealed class RejectOnlineOrderValidator : AbstractValidator<RejectOnlineOrderCommand>
{
    public RejectOnlineOrderValidator() => RuleFor(x => x.Reason).MaximumLength(200);
}

public sealed class RejectOnlineOrderHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<RejectOnlineOrderCommand, OnlineOrderRequestDto>
{
    public async Task<OnlineOrderRequestDto> Handle(RejectOnlineOrderCommand request, CancellationToken ct)
    {
        var entity = await db.Set<OnlineOrderRequest>().FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            ?? throw new NotFoundException("Order request", request.Id);
        currentUser.EnsureCanAccess(entity.BranchId);

        try { entity.Reject(request.Reason); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return (await OnlineOrderRequestReader.ToDtosAsync(db, [entity], ct))[0];
    }
}

// ---- On/off switch ----

public sealed record OnlineOrderingSettingsDto(bool Enabled);

public sealed record GetOnlineOrderingSettingsQuery : IRequest<OnlineOrderingSettingsDto>;

public sealed class GetOnlineOrderingSettingsHandler(IAppDbContext db)
    : IRequestHandler<GetOnlineOrderingSettingsQuery, OnlineOrderingSettingsDto>
{
    public async Task<OnlineOrderingSettingsDto> Handle(GetOnlineOrderingSettingsQuery request, CancellationToken ct) =>
        new(await db.Set<BusinessSettings>().AsNoTracking().AnyAsync(s => s.OnlineOrderingEnabled, ct));
}

public sealed record SetOnlineOrderingCommand(bool Enabled) : IRequest<OnlineOrderingSettingsDto>;

public sealed class SetOnlineOrderingHandler(IAppDbContext db, ITenantContext tenantContext)
    : IRequestHandler<SetOnlineOrderingCommand, OnlineOrderingSettingsDto>
{
    public async Task<OnlineOrderingSettingsDto> Handle(SetOnlineOrderingCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        var settings = await db.Set<BusinessSettings>().FirstOrDefaultAsync(ct);
        if (settings is null)
        {
            settings = new BusinessSettings(Guid.NewGuid(), tenantId);
            db.Set<BusinessSettings>().Add(settings);
        }
        settings.SetOnlineOrdering(request.Enabled);
        await db.SaveChangesAsync(ct);
        return new OnlineOrderingSettingsDto(settings.OnlineOrderingEnabled);
    }
}

internal static class OnlineOrderRequestReader
{
    public static async Task<IReadOnlyList<OnlineOrderRequestDto>> ToDtosAsync(
        IAppDbContext db, IReadOnlyList<OnlineOrderRequest> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var lines = (await db.Set<OnlineOrderRequestLine>().AsNoTracking()
                .Where(l => ids.Contains(l.RequestId))
                .OrderBy(l => l.SortOrder)
                .ToListAsync(ct))
            .ToLookup(l => l.RequestId);

        return rows.Select(r => new OnlineOrderRequestDto(
            r.Id, r.BranchId, r.TableCode, r.Type, r.Type.ToString(),
            r.GuestName, r.Phone, r.Address, r.Notes,
            r.Currency, r.EstimatedTotal,
            r.Status, r.Status.ToString(),
            r.OrderId, r.OrderNumber, r.RejectionReason,
            r.CreatedAt, r.DecidedAt,
            lines[r.Id].Select(l => new OnlineOrderRequestLineDto(
                l.ProductId, l.ProductName, l.Quantity, l.UnitPrice, l.Notes)).ToList())).ToList();
    }
}
