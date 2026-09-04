using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Catalog.Application.Products.Dtos;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using ProductBarcode = CloudRestaurent.Modules.Catalog.Domain.ProductBarcode;

namespace CloudRestaurent.Modules.Catalog.Application.Products.Queries;

/// <summary>
/// POS scan resolution. Tries the ProductBarcodes table first (the new
/// multi-barcode model), then falls back to matching Product.Sku — which
/// also doubles as a barcode in this product. Returns null if nothing
/// resolves so the caller can fall back to substring search.
/// </summary>
public sealed record GetProductByBarcodeQuery(string Code) : IRequest<ProductDto?>;

public sealed class GetProductByBarcodeHandler(IAppDbContext db)
    : IRequestHandler<GetProductByBarcodeQuery, ProductDto?>
{
    public async Task<ProductDto?> Handle(GetProductByBarcodeQuery request, CancellationToken ct)
    {
        var code = request.Code.Trim();
        if (string.IsNullOrEmpty(code)) return null;

        // Primary path: ProductBarcodes table — multi-barcode parity with
        // legacy POS clients that print supplier + in-house EANs both.
        var fromBarcode = await db.Set<ProductBarcode>().AsNoTracking()
            .Where(b => b.Code == code)
            .Select(b => b.ProductId)
            .FirstOrDefaultAsync(ct);

        Guid? matchedId = fromBarcode == Guid.Empty ? null : fromBarcode;

        // SKU fallback — the user explicitly chose SKU=barcode for ad-hoc
        // items, so a scan that doesn't have a row in ProductBarcodes can
        // still resolve.
        if (matchedId is null)
        {
            var fromSku = await db.Set<Product>().AsNoTracking()
                .Where(p => p.Sku == code && p.IsActive)
                .Select(p => p.Id)
                .FirstOrDefaultAsync(ct);
            if (fromSku != Guid.Empty) matchedId = fromSku;
        }

        if (matchedId is null) return null;

        var id = matchedId.Value;
        var dto = await db.Set<Product>().AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => new ProductDto(
                p.Id, p.CategoryId, p.UnitId, p.BrandId, p.TaxRateId,
                p.Sku, p.Name, p.Description, p.Barcode,
                p.BasePrice.Amount, p.BasePrice.Currency,
                EF.Property<decimal?>(p, "CostPriceAmount"),
                EF.Property<string?>(p, "CostPriceCurrency"),
                (int)p.Type, p.Type.ToString(),
                p.ImageUrl, p.HsnCode, p.ReorderPoint, p.Weight,
                p.IsTaxable, p.IsSold, p.IsPurchased,
                p.IsActive, p.IsAvailable, p.IsStockTracked,
                p.MergeItem, p.AllowNegativeStock, p.PrintOnKot1, p.PrintOnKot2,
                Array.Empty<ProductBarcodeDto>()))
            .FirstOrDefaultAsync(ct);

        if (dto is null) return null;

        var barcodes = await db.Set<ProductBarcode>().AsNoTracking()
            .Where(b => b.ProductId == id)
            .OrderByDescending(b => b.IsPrimary)
            .ThenBy(b => b.Code)
            .Select(b => new ProductBarcodeDto(b.Id, b.Code, b.IsPrimary))
            .ToListAsync(ct);

        return dto with { Barcodes = barcodes };
    }
}
