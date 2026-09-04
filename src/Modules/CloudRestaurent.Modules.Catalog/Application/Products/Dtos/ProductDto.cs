namespace CloudRestaurent.Modules.Catalog.Application.Products.Dtos;

public sealed record ProductDto(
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
    int Type,
    string TypeName,
    string? ImageUrl,
    string? HsnCode,
    decimal? ReorderPoint,
    decimal? Weight,
    bool IsTaxable,
    bool IsSold,
    bool IsPurchased,
    bool IsActive,
    bool IsAvailable,
    bool IsStockTracked,
    bool MergeItem,
    bool AllowNegativeStock,
    bool PrintOnKot1,
    bool PrintOnKot2,
    IReadOnlyList<ProductBarcodeDto> Barcodes,
    /// <summary>
    /// What this product actually sells for at the branch that was asked about, after
    /// price rules. Equals <c>BasePriceAmount</c> when no rule applies, or when the
    /// caller didn't name a branch.
    /// </summary>
    decimal EffectivePriceAmount = 0m,
    /// <summary>The price rule that won, if one did — shown on the POS tile.</summary>
    string? AppliedRuleName = null,
    /// <summary>False when the product is sold only at the branches in <see cref="BranchIds"/>.</summary>
    bool IsAvailableAtAllBranches = true,
    /// <summary>The outlets it's sold at. Empty when it's sold at all of them.</summary>
    IReadOnlyList<Guid>? BranchIds = null);
