using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Inventory.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;
using CloudRestaurent.Modules.Contacts.Domain;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Inventory.Application.Queries;

/// <summary>
/// One movement, with the resulting stock level after it — the "how did we get here"
/// column that makes a stock figure auditable instead of a number you have to trust.
/// </summary>
public sealed record StockHistoryRowDto(
    Guid Id,
    Guid BranchId,
    string BranchName,
    StockMovementType Type,
    string TypeName,
    /// <summary>Signed change in the product's own unit: negative for a sale or wastage.</summary>
    decimal QuantityChange,
    /// <summary>Stock level after this movement.</summary>
    decimal NewQuantity,
    DateTimeOffset OccurredAt,
    string? Reference,
    /// <summary>Customer on a sale/return, supplier on a receipt; null for internal moves.</summary>
    string? ContactName,
    string? Notes);

/// <summary>Everything that moved a product's stock, and the totals behind it.</summary>
public sealed record ProductStockHistoryDto(
    Guid ProductId,
    string ProductName,
    string ProductSku,
    string UnitCode,
    Guid? BranchId,
    string BranchName,
    // What came in…
    decimal TotalPurchased,
    decimal TotalTransferredIn,
    decimal TotalSaleReturned,
    decimal TotalAdjustedIn,
    // …and what went out (all positive numbers; the sign is in the label).
    decimal TotalSold,
    decimal TotalWasted,
    decimal TotalTransferredOut,
    decimal TotalPurchaseReturned,
    decimal TotalAdjustedOut,
    /// <summary>The live balance from StockBalance, not a sum of history.</summary>
    decimal CurrentStock,
    IReadOnlyList<StockHistoryRowDto> Rows);

public sealed record GetProductStockHistoryQuery(Guid ProductId, Guid? BranchId = null)
    : IRequest<ProductStockHistoryDto>;

public sealed class GetProductStockHistoryHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetProductStockHistoryQuery, ProductStockHistoryDto>
{
    public async Task<ProductStockHistoryDto> Handle(
        GetProductStockHistoryQuery request, CancellationToken ct)
    {
        var product = await db.Set<Product>().AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == request.ProductId, ct)
            ?? throw new NotFoundException("Product", request.ProductId);

        var unitCode = await db.Set<Unit>().AsNoTracking()
            .Where(u => u.Id == product.UnitId)
            .Select(u => u.Code)
            .FirstOrDefaultAsync(ct) ?? "";

        var movements = db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.ProductId == request.ProductId);
        var balances = db.Set<StockBalance>().AsNoTracking()
            .Where(b => b.ProductId == request.ProductId);

        // Same branch rules as everywhere else: you see your own outlets, and asking for
        // someone else's is refused rather than silently emptied.
        if (request.BranchId is { } scopedBranch)
        {
            currentUser.EnsureCanAccess(scopedBranch);
            movements = movements.Where(m => m.BranchId == scopedBranch);
            balances = balances.Where(b => b.BranchId == scopedBranch);
        }
        else if (!currentUser.CanAccessAllBranches)
        {
            var allowedBranches = currentUser.BranchIds;
            movements = movements.Where(m => allowedBranches.Contains(m.BranchId));
            balances = balances.Where(b => allowedBranches.Contains(b.BranchId));
        }

        var rows = await (
            from m in movements
            join br in db.Set<Branch>().AsNoTracking() on m.BranchId equals br.Id
            join c in db.Set<Customer>().AsNoTracking() on m.ContactId equals (Guid?)c.Id into contacts
            from contact in contacts.DefaultIfEmpty()
            orderby m.OccurredAt, m.CreatedAt, m.Id
            select new
            {
                m.Id, m.BranchId, BranchName = br.Name, m.Type,
                m.QuantityInProductUnit, m.OccurredAt, m.Reference, m.Notes,
                ContactName = contact != null
                    ? (contact.SupplierBusinessName ?? contact.FullName)
                    : null
            }).ToListAsync(ct);

        // Running balance, oldest first. QuantityInProductUnit already carries the sign
        // the movement type demands, so this is a plain accumulation.
        var history = new List<StockHistoryRowDto>(rows.Count);
        var running = 0m;
        foreach (var r in rows)
        {
            running += r.QuantityInProductUnit;
            history.Add(new StockHistoryRowDto(
                r.Id, r.BranchId, r.BranchName, r.Type, r.Type.ToString(),
                r.QuantityInProductUnit, running, r.OccurredAt, r.Reference,
                r.ContactName, r.Notes));
        }

        decimal SumIn(StockMovementType t) =>
            rows.Where(r => r.Type == t).Sum(r => Math.Abs(r.QuantityInProductUnit));

        // An adjustment can go either way, so it's split by the sign that was recorded.
        var adjustments = rows.Where(r => r.Type == StockMovementType.Adjustment).ToList();

        var currentStock = await balances.SumAsync(b => (decimal?)b.Quantity, ct) ?? 0m;

        var branchName = request.BranchId is { } b2
            ? await db.Set<Branch>().AsNoTracking()
                .Where(x => x.Id == b2).Select(x => x.Name).FirstOrDefaultAsync(ct) ?? "—"
            : "All locations";

        // Newest first for display — the running balance was computed oldest-first above.
        history.Reverse();

        return new ProductStockHistoryDto(
            product.Id, product.Name, product.Sku ?? "", unitCode,
            request.BranchId, branchName,
            SumIn(StockMovementType.Purchase),
            SumIn(StockMovementType.TransferIn),
            SumIn(StockMovementType.SaleReturn),
            adjustments.Where(a => a.QuantityInProductUnit > 0).Sum(a => a.QuantityInProductUnit),
            SumIn(StockMovementType.Sale),
            SumIn(StockMovementType.Wastage),
            SumIn(StockMovementType.TransferOut),
            SumIn(StockMovementType.PurchaseReturn),
            Math.Abs(adjustments.Where(a => a.QuantityInProductUnit < 0).Sum(a => a.QuantityInProductUnit)),
            currentStock,
            history);
    }
}
