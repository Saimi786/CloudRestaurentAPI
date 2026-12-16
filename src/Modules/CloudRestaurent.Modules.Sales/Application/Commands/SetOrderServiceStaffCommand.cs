using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Commands;

/// <summary>Put a member of staff down as having served an open order, or clear it.</summary>
public sealed record SetOrderServiceStaffCommand(Guid OrderId, Guid? UserId) : IRequest<OrderDto>, IExclusiveCommand;

public sealed class SetOrderServiceStaffHandler(
    IAppDbContext db, ICurrentUser currentUser, ITenantContext tenantContext, IIdentityService identity)
    : IRequestHandler<SetOrderServiceStaffCommand, OrderDto>
{
    public async Task<OrderDto> Handle(SetOrderServiceStaffCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        var order = await db.Set<Order>().FirstOrDefaultAsync(o => o.Id == request.OrderId, ct)
            ?? throw new NotFoundException("Order", request.OrderId);
        currentUser.EnsureCanAccess(order.BranchId);

        string? name = null;
        if (request.UserId is { } userId)
        {
            var user = await identity.GetUserAsync(userId, tenantId, ct)
                ?? throw new NotFoundException("User", userId);
            if (!user.IsActive)
                throw new BusinessRuleException($"{user.FullName} is deactivated and can't be assigned to an order.");
            // Someone tied to specific outlets can't be serving at one they don't work at.
            if (user.BranchIds.Count > 0 && !user.BranchIds.Contains(order.BranchId))
                throw new BusinessRuleException($"{user.FullName} doesn't work at this branch.");
            name = user.FullName;
        }

        try { order.SetServiceStaff(request.UserId, name); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return await OrderDtoBuilder.BuildAsync(db, order, ct);
    }
}

/// <summary>
/// The people a cashier can pick as service staff at a branch. A narrow read of the user
/// list — names only — because the full user admin endpoint is rightly closed to cashiers.
/// </summary>
public sealed record GetServiceStaffQuery(Guid BranchId, IReadOnlyList<string> Roles)
    : IRequest<IReadOnlyList<ServiceStaffDto>>;

public sealed class GetServiceStaffHandler(
    ICurrentUser currentUser, ITenantContext tenantContext, IIdentityService identity)
    : IRequestHandler<GetServiceStaffQuery, IReadOnlyList<ServiceStaffDto>>
{
    public async Task<IReadOnlyList<ServiceStaffDto>> Handle(GetServiceStaffQuery request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");
        currentUser.EnsureCanAccess(request.BranchId);

        var users = await identity.ListUsersAsync(tenantId, includeInactive: false, ct);
        return users
            .Where(u => u.Roles.Any(r => request.Roles.Contains(r)))
            // No branch rows means the user isn't tied to particular outlets.
            .Where(u => u.BranchIds.Count == 0 || u.BranchIds.Contains(request.BranchId))
            // Platform support logins live in the tenant but aren't the customer's staff.
            .Where(u => !u.Email.EndsWith("@platform.local", StringComparison.OrdinalIgnoreCase))
            .OrderBy(u => u.FullName)
            .Select(u => new ServiceStaffDto(u.Id, u.FullName, u.Roles))
            .ToList();
    }
}
