using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Reports;

public sealed record ServiceStaffRow(
    Guid? StaffId, string StaffName, int OrderCount, decimal Subtotal, decimal Grand, decimal AverageOrder);

/// <summary>
/// Closed sales grouped by who served them. Orders nobody was assigned to come back as
/// one "Unassigned" row rather than being dropped, so the totals still add up to the
/// sales summary for the same period.
/// </summary>
public sealed record GetServiceStaffReportQuery(DateTimeOffset From, DateTimeOffset To, Guid? BranchId)
    : IRequest<IReadOnlyList<ServiceStaffRow>>;

public sealed class GetServiceStaffReportHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetServiceStaffReportQuery, IReadOnlyList<ServiceStaffRow>>
{
    public async Task<IReadOnlyList<ServiceStaffRow>> Handle(GetServiceStaffReportQuery request, CancellationToken ct)
    {
        var orders = db.Set<Order>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Closed
                     && o.ClosedAt >= request.From
                     && o.ClosedAt < request.To);

        if (request.BranchId is { } branchId)
        {
            currentUser.EnsureCanAccess(branchId);
            orders = orders.Where(o => o.BranchId == branchId);
        }
        else if (!currentUser.CanAccessAllBranches)
        {
            var allowed = currentUser.BranchIds;
            orders = orders.Where(o => allowed.Contains(o.BranchId));
        }

        var grouped = await orders
            .GroupBy(o => o.ServiceStaffId)
            .Select(g => new
            {
                StaffId = g.Key,
                // The latest snapshot wins if the person was renamed mid-period.
                Name = g.Max(o => o.ServiceStaffName),
                Count = g.Count(),
                Subtotal = g.Sum(o => o.SubtotalAmount),
                Grand = g.Sum(o => o.GrandTotalAmount)
            })
            .ToListAsync(ct);

        return grouped
            .OrderByDescending(g => g.Grand)
            .Select(g => new ServiceStaffRow(
                g.StaffId,
                g.StaffId is null ? "Unassigned" : g.Name ?? "Unknown",
                g.Count, g.Subtotal, g.Grand,
                g.Count == 0 ? 0 : Math.Round(g.Grand / g.Count, 2)))
            .ToList();
    }
}
