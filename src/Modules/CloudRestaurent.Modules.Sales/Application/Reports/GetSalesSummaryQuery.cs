using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Reports;

public sealed record GetSalesSummaryQuery(
    DateTimeOffset From, DateTimeOffset To, Guid? BranchId,
    /// <summary>
    /// The viewer's offset from UTC in minutes (Pakistan = 300). Sales are grouped into
    /// days on that clock; without it a sale at 2 a.m. local lands on the previous day.
    /// </summary>
    int UtcOffsetMinutes = 0)
    : IRequest<SalesSummaryDto>;

public sealed class GetSalesSummaryHandler(IAppDbContext db, ICurrentUser user)
    : IRequestHandler<GetSalesSummaryQuery, SalesSummaryDto>
{
    public async Task<SalesSummaryDto> Handle(GetSalesSummaryQuery request, CancellationToken ct)
    {
        var orders = db.Set<Order>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Closed
                     && o.ClosedAt >= request.From
                     && o.ClosedAt < request.To);
        var scope = user.ReportScope(request.BranchId);
        if (scope is not null) orders = orders.Where(o => scope.Contains(o.BranchId));

        var rows = await orders
            .Select(o => new {
                ClosedAt = o.ClosedAt!.Value,
                o.SubtotalAmount, o.TaxAmount, o.GrandTotalAmount,
                DiscountAmount = o.DiscountAmount + o.PromotionDiscountAmount + o.RewardPointsRedeemedAmount
            })
            .ToListAsync(ct);
        var offset = TimeSpan.FromMinutes(Math.Clamp(request.UtcOffsetMinutes, -14 * 60, 14 * 60));

        var byDay = rows
            .GroupBy(r => r.ClosedAt.ToOffset(offset).Date)
            .OrderBy(g => g.Key)
            .Select(g => new SalesByDayRow(
                DateOnly.FromDateTime(g.Key),
                g.Count(),
                g.Sum(x => x.SubtotalAmount),
                g.Sum(x => x.TaxAmount),
                g.Sum(x => x.DiscountAmount),
                g.Sum(x => x.GrandTotalAmount),
                g.Min(x => x.ClosedAt),
                g.Max(x => x.ClosedAt)))
            .ToList();

        var refunds = db.Set<Refund>().AsNoTracking()
            .Where(r => r.RefundedAt >= request.From && r.RefundedAt < request.To);
        if (scope is not null) refunds = refunds.Where(r => scope.Contains(r.BranchId));
        var refundTotal = await refunds.SumAsync(r => (decimal?)r.Amount, ct) ?? 0m;

        var subtotal = rows.Sum(r => r.SubtotalAmount);
        var tax = rows.Sum(r => r.TaxAmount);
        var discount = rows.Sum(r => r.DiscountAmount);
        var grand = rows.Sum(r => r.GrandTotalAmount);

        return new SalesSummaryDto(
            request.From, request.To,
            rows.Count, subtotal, tax, discount, grand, refundTotal,
            grand - refundTotal,
            byDay);
    }
}
