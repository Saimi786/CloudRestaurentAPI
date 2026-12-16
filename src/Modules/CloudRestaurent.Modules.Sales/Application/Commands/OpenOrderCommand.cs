using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

public sealed record OpenOrderCommand(
    Guid BranchId,
    Guid? TableId,
    Guid? CustomerId,
    OrderType Type,
    string? Notes,
    /// <summary>
    /// Open a second ticket on a table that already has one — two parties sharing, or a split
    /// bill. Without it the request is refused with a 409, since it is nearly always a mistake.
    /// </summary>
    bool ShareTable = false) : IRequest<OrderDto>, IExclusiveCommand;

public sealed class OpenOrderValidator : AbstractValidator<OpenOrderCommand>
{
    public OpenOrderValidator()
    {
        RuleFor(x => x.BranchId).NotEmpty();
        RuleFor(x => x.Type).IsInEnum();
        RuleFor(x => x.Notes).MaximumLength(2000);
    }
}

public sealed class OpenOrderHandler(
    IAppDbContext db,
    ITenantContext tenantContext,
    ICurrentUser currentUser,
    IKitchenNotifier kitchen,
    IReferenceCounterService referenceCounters,
    IVerticalContext vertical,
    IIdentityService identity)
    : IRequestHandler<OpenOrderCommand, OrderDto>
{
    public async Task<OrderDto> Handle(OpenOrderCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        currentUser.EnsureCanAccess(request.BranchId);

        // Dine-in belongs to a dining room. A retail tenant has no tables to seat anyone
        // at, and a dine-in ticket there would only distort their order-type reporting.
        if (request.Type == OrderType.DineIn && !await vertical.IsAsync(BusinessType.Restaurant, ct))
            throw new BusinessRuleException("Dine-in orders are only available to restaurants.");

        var branch = await db.Set<Branch>().AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == request.BranchId, ct)
            ?? throw new NotFoundException("Branch", request.BranchId);

        var company = await db.Set<Company>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == branch.CompanyId, ct)
            ?? throw new NotFoundException("Company", branch.CompanyId);

        if (request.TableId is { } tableId)
        {
            var table = await db.Set<RestaurantTable>().FirstOrDefaultAsync(t => t.Id == tableId, ct)
                ?? throw new NotFoundException("Table", tableId);
            if (table.BranchId != branch.Id)
                throw new BusinessRuleException("Table does not belong to the selected branch.");
            if (table.Status == TableStatus.OutOfService)
                throw new BusinessRuleException("Cannot seat guests at an out-of-service table.");
            if (!request.ShareTable)
            {
                var openNumber = await db.Set<Order>().AsNoTracking()
                    .Where(o => o.TableId == tableId && o.Status == OrderStatus.Open)
                    .Select(o => o.OrderNumber ?? "an order").FirstOrDefaultAsync(ct);
                if (openNumber is not null)
                    throw new ConflictException($"Table {table.Code} already has {openNumber} open.");
            }
            table.SetStatus(TableStatus.Occupied);
        }

        if (request.CustomerId is { } cid &&
            !await db.Set<Customer>().AnyAsync(c => c.Id == cid && c.IsActive, ct))
            throw new NotFoundException("Customer", cid);

        var order = new Order(
            Guid.NewGuid(), tenantId, branch.Id,
            request.TableId, request.CustomerId,
            request.Type, company.DefaultCurrency,
            string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes!.Trim());

        // Sequential per branch, but the branch code goes IN the number: the sequence
        // restarts at each outlet while the unique index on (TenantId, OrderNumber) is
        // tenant-wide, so a plain "SAL-00001" collided the moment a second branch took
        // its first order. "SAL-DHA5-00001" is also the number support can look up
        // without having to ask which outlet it came from.
        var branchTag = string.IsNullOrWhiteSpace(branch.Code)
            ? branch.Id.ToString("N")[..4].ToUpperInvariant()
            : branch.Code.Trim().ToUpperInvariant();
        var prefix = await db.Set<BusinessSettings>().AsNoTracking().Select(s => s.SalesPrefix).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(prefix)) prefix = "SAL";
        var orderNumber = await referenceCounters.NextAsync(
            tenantId, branch.Id, "Sale", $"{prefix.Trim()}-{branchTag}", ct);
        order.SetOrderNumber(orderNumber);

        // A waiter opening a ticket is the one serving it. Anyone else ringing up a sale
        // (a cashier taking orders for the floor) picks the server explicitly.
        if (currentUser.IsInRole("Waiter") && currentUser.UserId is { } waiterId)
        {
            var waiter = await identity.GetUserAsync(waiterId, tenantId, ct);
            if (waiter is not null) order.SetServiceStaff(waiter.Id, waiter.FullName);
        }

        db.Set<Order>().Add(order);

        // Nothing goes to the kitchen yet: an empty ticket is not an order. The kitchen
        // hears about it when items are sent (see SendToKitchenCommand).
        await db.SaveChangesAsync(ct);

        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}
