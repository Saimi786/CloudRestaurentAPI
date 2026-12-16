using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Catalog.Application.Products.Common;
using CloudRestaurent.Modules.Catalog.Application.Products.Dtos;
using CloudRestaurent.Domain.Common;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Brand = CloudRestaurent.Modules.Catalog.Domain.Brand;
using Category = CloudRestaurent.Modules.Catalog.Domain.Category;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using ProductType = CloudRestaurent.Modules.Catalog.Domain.ProductType;
using TaxRate = CloudRestaurent.Modules.Tax.Domain.TaxRate;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Catalog.Application.Products.Commands;

public sealed record UpdateProductCommand(
    Guid Id,
    Guid CategoryId,
    Guid UnitId,
    Guid? BrandId,
    Guid? TaxRateId,
    string? Sku,
    string Name,
    string? Description,
    string? Barcode,
    decimal BasePriceAmount,
    string BasePriceCurrency,
    decimal? CostPriceAmount,
    string? CostPriceCurrency,
    ProductType Type = ProductType.Goods,
    string? ImageUrl = null,
    string? HsnCode = null,
    decimal? ReorderPoint = null,
    decimal? Weight = null,
    bool IsTaxable = true,
    bool IsSold = true,
    bool IsPurchased = true,
    bool IsStockTracked = false,
    bool MergeItem = true,
    bool AllowNegativeStock = true,
    bool PrintOnKot1 = false,
    bool PrintOnKot2 = false,
    /// <summary>False restricts the product to <paramref name="BranchIds"/>.</summary>
    bool AvailableAtAllBranches = true,
    IReadOnlyList<Guid>? BranchIds = null) : IRequest<ProductDto>, IExclusiveCommand;

public sealed class UpdateProductValidator : AbstractValidator<UpdateProductCommand>
{
    public UpdateProductValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.CategoryId).NotEmpty();
        RuleFor(x => x.UnitId).NotEmpty();
        // SKU is optional — see CreateProductCommand.
        RuleFor(x => x.Sku).MaximumLength(50);
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Description).MaximumLength(2000);
        RuleFor(x => x.Barcode).MaximumLength(100);
        RuleFor(x => x.BasePriceAmount).GreaterThanOrEqualTo(0);
        RuleFor(x => x.BasePriceCurrency).NotEmpty().Length(3).Matches("^[A-Z]{3}$");
        RuleFor(x => x.CostPriceAmount).GreaterThanOrEqualTo(0).When(x => x.CostPriceAmount.HasValue);
        RuleFor(x => x.CostPriceCurrency).Length(3).Matches("^[A-Z]{3}$")
            .When(x => !string.IsNullOrEmpty(x.CostPriceCurrency));
        RuleFor(x => x.ImageUrl).MaximumLength(500);
        RuleFor(x => x.HsnCode).MaximumLength(50);
        RuleFor(x => x.ReorderPoint).GreaterThanOrEqualTo(0).When(x => x.ReorderPoint.HasValue);
        RuleFor(x => x.Weight).GreaterThanOrEqualTo(0).When(x => x.Weight.HasValue);
    }
}

public sealed class UpdateProductHandler(
    IAppDbContext db, ITenantContext tenantContext, IStockHistory stock, ILedgerPoster ledger) : IRequestHandler<UpdateProductCommand, ProductDto>
{
    public async Task<ProductDto> Handle(UpdateProductCommand request, CancellationToken ct)
    {
        var product = await db.Set<Product>().FirstOrDefaultAsync(p => p.Id == request.Id, ct)
            ?? throw new NotFoundException("Product", request.Id);

        if (!await db.Set<Category>().AnyAsync(c => c.Id == request.CategoryId, ct))
            throw new NotFoundException("Category", request.CategoryId);
        if (!await db.Set<Unit>().AnyAsync(u => u.Id == request.UnitId, ct))
            throw new NotFoundException("Unit", request.UnitId);
        if (request.BrandId is { } bid && !await db.Set<Brand>().AnyAsync(b => b.Id == bid, ct))
            throw new NotFoundException("Brand", bid);
        if (request.TaxRateId is { } trid && !await db.Set<TaxRate>().AnyAsync(t => t.Id == trid, ct))
            throw new NotFoundException("TaxRate", trid);
        var sku = string.IsNullOrWhiteSpace(request.Sku) ? null : request.Sku.Trim();
        if (sku is not null &&
            await db.Set<Product>().AnyAsync(p => p.Id != request.Id && p.Sku == sku, ct))
            throw new ConflictException($"A product with SKU '{sku}' already exists.");

        // What is on the shelf is counted in this unit: 10 KG would silently become 10 grams.
        if (product.UnitId != request.UnitId && await stock.HasMovedAsync(product.Id, ct))
            throw new BusinessRuleException(
                $"The unit of '{product.Name}' can't be changed because it already has stock records. " +
                "Add a new product with the right unit instead.");
        var entry = db.Entry(product);
        var oldCost = Domain.StockCost.Of(
            (decimal?)entry.Property("CostPriceAmount").CurrentValue, product.BasePrice.Amount, product.IsSold);

        product.Update(
            request.CategoryId, request.UnitId, sku, request.Name,
            request.Description, request.Barcode,
            new Money(request.BasePriceAmount, request.BasePriceCurrency),
            request.IsStockTracked);

        product.SetBrand(request.BrandId);
        product.SetTaxRate(request.TaxRateId);
        product.SetType(request.Type);
        product.SetImage(request.ImageUrl);
        product.SetHsnCode(request.HsnCode);
        product.SetReorderPoint(request.ReorderPoint);
        product.SetWeight(request.Weight);
        product.SetTaxable(request.IsTaxable);
        product.SetSoldPurchased(request.IsSold, request.IsPurchased);
        product.SetMergeItem(request.MergeItem);
        product.SetAllowNegativeStock(request.AllowNegativeStock);
        product.SetKotPrinters(request.PrintOnKot1, request.PrintOnKot2);

        if (request.CostPriceAmount.HasValue && !string.IsNullOrEmpty(request.CostPriceCurrency))
            product.SetCostPrice(new Money(request.CostPriceAmount.Value, request.CostPriceCurrency));
        else
            product.SetCostPrice(null);

        entry.Property("CostPriceAmount").CurrentValue = product.CostPrice?.Amount;
        entry.Property("CostPriceCurrency").CurrentValue = product.CostPrice?.Currency;
        // Replace the outlet assignment to match what was submitted.
        await ProductBranchWriter.ApplyAsync(
            db, product,
            tenantContext.TenantId ?? throw new UnauthorizedException("No tenant in current context."),
            request.AvailableAtAllBranches, request.BranchIds, ct);


        await db.SaveChangesAsync(ct);
        await ledger.PostCostChangeAsync(product.TenantId, product.Id, oldCost,
            Domain.StockCost.Of(product.CostPrice?.Amount, product.BasePrice.Amount, product.IsSold), ct);

        var costAmount = entry.Property("CostPriceAmount").CurrentValue as decimal?;
        var costCurrency = entry.Property("CostPriceCurrency").CurrentValue as string;

        return new ProductDto(
            product.Id, product.CategoryId, product.UnitId, product.BrandId, product.TaxRateId,
            product.Sku, product.Name, product.Description, product.Barcode,
            product.BasePrice.Amount, product.BasePrice.Currency,
            costAmount, costCurrency,
            (int)product.Type, product.Type.ToString(),
            product.ImageUrl, product.HsnCode, product.ReorderPoint, product.Weight,
            product.IsTaxable, product.IsSold, product.IsPurchased,
            product.IsActive, product.IsAvailable, product.IsStockTracked,
            product.MergeItem, product.AllowNegativeStock, product.PrintOnKot1, product.PrintOnKot2,
            Array.Empty<ProductBarcodeDto>(),
            EffectivePriceAmount: product.BasePrice.Amount,
            AppliedRuleName: null,
            // Echo the scope just written, so the caller needn't re-read the product.
            IsAvailableAtAllBranches: request.AvailableAtAllBranches,
            BranchIds: request.AvailableAtAllBranches ? [] : (request.BranchIds ?? []).ToList());
    }
}
