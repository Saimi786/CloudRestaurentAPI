using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Quotations;

public sealed record QuotationLineDto(
    Guid Id,
    Guid ProductId,
    string ProductSku,
    string ProductName,
    decimal Quantity,
    decimal UnitPrice,
    decimal TaxRatePercentage,
    decimal LineSubtotal,
    decimal TaxAmount,
    decimal LineGrandTotal,
    string? Notes);

public sealed record QuotationDto(
    Guid Id,
    string Number,
    Guid BranchId,
    string BranchName,
    Guid? CustomerId,
    string? CustomerName,
    QuotationStatus Status,
    string StatusName,
    /// <summary>Open but past its validity date. Still editable; must be re-dated before it converts.</summary>
    bool IsExpired,
    string Currency,
    DateOnly? ValidUntil,
    string? Notes,
    decimal SubtotalAmount,
    decimal TaxAmount,
    decimal DiscountAmount,
    decimal GrandTotalAmount,
    Guid? ConvertedOrderId,
    string? ConvertedOrderNumber,
    DateTimeOffset CreatedAt,
    IReadOnlyList<QuotationLineDto> Lines);

public sealed record QuotationSummaryDto(
    Guid Id,
    string Number,
    Guid BranchId,
    string BranchName,
    string? CustomerName,
    QuotationStatus Status,
    string StatusName,
    bool IsExpired,
    string Currency,
    DateOnly? ValidUntil,
    int LineCount,
    decimal GrandTotalAmount,
    Guid? ConvertedOrderId,
    DateTimeOffset CreatedAt);

/// <summary>What a quotation turned into: the sale to open on the till.</summary>
public sealed record QuotationConversionDto(Guid QuotationId, Guid OrderId, string? OrderNumber);

internal static class QuotationDtoBuilder
{
    public static async Task<QuotationDto> BuildAsync(IAppDbContext db, Quotation q, CancellationToken ct)
    {
        var branchName = await db.Set<Branch>().AsNoTracking()
            .Where(b => b.Id == q.BranchId).Select(b => b.Name).FirstOrDefaultAsync(ct) ?? "";

        string? customerName = null;
        if (q.CustomerId is { } cid)
            customerName = await db.Set<Customer>().AsNoTracking()
                .Where(c => c.Id == cid).Select(c => c.FullName).FirstOrDefaultAsync(ct);

        string? orderNumber = null;
        if (q.ConvertedOrderId is { } oid)
            orderNumber = await db.Set<Order>().AsNoTracking()
                .Where(o => o.Id == oid).Select(o => o.OrderNumber).FirstOrDefaultAsync(ct);

        var lines = await db.Set<QuotationLine>().AsNoTracking()
            .Where(l => l.QuotationId == q.Id)
            .OrderBy(l => l.SortOrder)
            .Select(l => new QuotationLineDto(
                l.Id, l.ProductId, l.ProductSku, l.ProductName,
                l.Quantity, l.UnitPrice, l.TaxRatePercentage,
                l.LineSubtotal, l.TaxAmount, l.LineGrandTotal, l.Notes))
            .ToListAsync(ct);

        return new QuotationDto(
            q.Id, q.Number, q.BranchId, branchName,
            q.CustomerId, customerName,
            q.Status, q.Status.ToString(),
            q.IsExpired(DateOnly.FromDateTime(DateTime.Now)),
            q.Currency, q.ValidUntil, q.Notes,
            q.SubtotalAmount, q.TaxAmount, q.DiscountAmount, q.GrandTotalAmount,
            q.ConvertedOrderId, orderNumber,
            q.CreatedAt, lines);
    }
}
