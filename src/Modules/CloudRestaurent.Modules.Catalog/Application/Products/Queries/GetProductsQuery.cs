using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Catalog.Application.Products.Common;
using CloudRestaurent.Modules.Catalog.Application.Products.Dtos;
using CloudRestaurent.Modules.Catalog.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Linq;

namespace CloudRestaurent.Modules.Catalog.Application.Products.Queries;

public sealed record GetProductsQuery(
    Guid? CategoryId = null,
    Guid? BrandId = null,
    string? Search = null,
    bool IncludeInactive = false,
    /// <summary>When set, prices come back resolved for this branch.</summary>
    Guid? BranchId = null,
    /// <summary>Dine-in 0, takeaway 1, delivery 2 — so tiles show that order type's price.</summary>
    int? OrderType = null) : IRequest<IReadOnlyList<ProductDto>>;

public sealed class GetProductsHandler(IAppDbContext db, IPriceResolver priceResolver)
    : IRequestHandler<GetProductsQuery, IReadOnlyList<ProductDto>>
{
    public async Task<IReadOnlyList<ProductDto>> Handle(GetProductsQuery request, CancellationToken ct)
    {
        var query = db.Set<Product>().AsNoTracking();
        if (request.CategoryId is { } cid) query = query.Where(p => p.CategoryId == cid);
        if (request.BrandId is { } bid) query = query.Where(p => p.BrandId == bid);
        if (!request.IncludeInactive) query = query.Where(p => p.IsActive);
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var s = request.Search.Trim();
            query = query.Where(p => p.Name.Contains(s) || (p.Sku != null && p.Sku.Contains(s)));
        }

        // Project everything except barcodes in SQL — shadow properties only
        // resolve in the query-side translation, so we keep that intact and
        // stitch barcodes in afterwards with a record `with` expression.
        var products = await query
            .OrderBy(p => p.Name)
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
            .ToListAsync(ct);

        // Default the effective price to the base price; the branch pass below overrides
        // whatever a rule actually covers.
        products = products
            .Select(p => p with { EffectivePriceAmount = p.BasePriceAmount })
            .ToList();

        // List endpoint stays cheap: only the primary barcode rides along for
        // display ("Coke 330ml — 6291041500213"). The manage-screen fetches
        // the full set through GetProductById.
        var productIds = products.Select(p => p.Id).ToList();
        var primaryByProduct = await db.Set<ProductBarcode>().AsNoTracking()
            .Where(b => productIds.Contains(b.ProductId) && b.IsPrimary)
            .ToDictionaryAsync(b => b.ProductId, b => new ProductBarcodeDto(b.Id, b.Code, true), ct);

        // A product restricted to certain outlets must not appear at the others.
        if (request.BranchId is { } scopeBranch)
        {
            var allowed = await db.Set<CloudRestaurent.Modules.Catalog.Domain.ProductBranch>()
                .AsNoTracking()
                .Where(pb => pb.BranchId == scopeBranch)
                .Select(pb => pb.ProductId)
                .ToListAsync(ct);
            var allowedSet = allowed.ToHashSet();

            var restricted = await db.Set<Product>().AsNoTracking()
                .Where(x => !x.IsAvailableAtAllBranches)
                .Select(x => x.Id)
                .ToListAsync(ct);
            var restrictedSet = restricted.ToHashSet();

            products = products
                .Where(x => !restrictedSet.Contains(x.Id) || allowedSet.Contains(x.Id))
                .ToList();
        }

        // Price rules are branch- and time-scoped, so a tile can only show the true
        // selling price once the caller says which branch it's for.
        if (request.BranchId is { } branchId)
        {
            var resolved = await priceResolver.ResolveManyAsync(
                products.Select(p => p.Id).ToList(), branchId, DateTime.Now, ct, request.OrderType);

            products = products.Select(p => resolved.TryGetValue(p.Id, out var r)
                ? p with { EffectivePriceAmount = r.Amount, AppliedRuleName = r.AppliedRuleName }
                : p).ToList();
        }

        // Which outlets each restricted product is sold at, so the catalogue screen can
        // say so without a second call.
        var scopes = await ProductBranchWriter.LoadAsync(
            db, products.Select(x => x.Id).ToList(), ct);
        var restrictedFlags = await db.Set<Product>().AsNoTracking()
            .Where(x => !x.IsAvailableAtAllBranches)
            .Select(x => x.Id)
            .ToListAsync(ct);
        var restrictedIds = restrictedFlags.ToHashSet();

        products = products.Select(x => x with
        {
            IsAvailableAtAllBranches = !restrictedIds.Contains(x.Id),
            BranchIds = scopes.GetValueOrDefault(x.Id, [])
        }).ToList();

        return products
            .Select(p => primaryByProduct.TryGetValue(p.Id, out var pri)
                ? p with { Barcodes = new[] { pri } }
                : p)
            .ToList();
    }
}
