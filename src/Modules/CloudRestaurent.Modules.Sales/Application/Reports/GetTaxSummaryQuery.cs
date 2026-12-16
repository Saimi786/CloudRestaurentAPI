using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Reports;

public sealed record TaxRateRow(
    decimal RatePercentage,
    decimal TaxableSales,    // sum of line subtotals at this rate
    decimal TaxCollected);   // sum of line tax amounts at this rate

public sealed record TaxSummaryDto(
    DateTimeOffset From,
    DateTimeOffset To,
    int OrderCount,
    decimal TotalTaxableSales,
    decimal TotalTaxCollected,
    IReadOnlyList<TaxRateRow> ByRate,
    decimal RefundedTax = 0m,
    decimal NetTax = 0m);

/// <summary>
/// Tax Report — groups closed-order line items by their snapshotted tax rate, so
/// the tax authority breakdown matches what was actually charged on each receipt
/// (not what the current TaxRate row says — those can change after the fact).
/// </summary>
public sealed record GetTaxSummaryQuery(
    DateTimeOffset From, DateTimeOffset To, Guid? BranchId)
    : IRequest<TaxSummaryDto>;

public sealed class GetTaxSummaryHandler(IAppDbContext db, ICurrentUser user)
    : IRequestHandler<GetTaxSummaryQuery, TaxSummaryDto>
{
    public async Task<TaxSummaryDto> Handle(GetTaxSummaryQuery request, CancellationToken ct)
    {
        // Closed orders only — open/voided orders haven't realized tax yet.
        var orderQuery = db.Set<Order>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Closed
                     && o.ClosedAt >= request.From
                     && o.ClosedAt < request.To);
        var scope = user.ReportScope(request.BranchId);
        if (scope is not null) orderQuery = orderQuery.Where(o => scope.Contains(o.BranchId));

        var orderIds = await orderQuery.Select(o => o.Id).ToListAsync(ct);

        // Tax given back with refunds made in the period, whenever the sale itself was.
        var refunds = db.Set<Refund>().AsNoTracking()
            .Where(r => r.RefundedAt >= request.From && r.RefundedAt < request.To);
        if (scope is not null) refunds = refunds.Where(r => scope.Contains(r.BranchId));
        var refundedTax = (await (
                from r in refunds
                join o in db.Set<Order>().AsNoTracking() on r.OrderId equals o.Id
                where o.TaxAmount > 0 && o.GrandTotalAmount > 0
                select new { r.Amount, o.TaxAmount, o.GrandTotalAmount }).ToListAsync(ct))
            .Sum(r => Math.Min(r.Amount, Math.Round(r.Amount * r.TaxAmount / r.GrandTotalAmount, 4)));

        var lines = await db.Set<OrderLine>().AsNoTracking()
            .Where(l => orderIds.Contains(l.OrderId))
            .Select(l => new { l.TaxRatePercentage, l.LineSubtotal, l.TaxAmount })
            .ToListAsync(ct);

        var byRate = lines
            .GroupBy(l => l.TaxRatePercentage)
            .OrderBy(g => g.Key)
            .Select(g => new TaxRateRow(
                g.Key,
                g.Sum(x => x.LineSubtotal),
                g.Sum(x => x.TaxAmount)))
            .ToList();

        return new TaxSummaryDto(
            request.From, request.To,
            orderIds.Count,
            byRate.Sum(r => r.TaxableSales),
            byRate.Sum(r => r.TaxCollected),
            byRate,
            refundedTax,
            byRate.Sum(r => r.TaxCollected) - refundedTax);
    }
}
