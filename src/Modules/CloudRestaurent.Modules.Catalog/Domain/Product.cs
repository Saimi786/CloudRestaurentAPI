using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Catalog.Domain;

public class Product : AuditableEntity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid CategoryId { get; private set; }
    public Guid UnitId { get; private set; }
    public Guid? BrandId { get; private set; }
    public Guid? TaxRateId { get; private set; }
    /// <summary>
    /// Optional stock-keeping code. Null when the business doesn't use SKUs — plenty of
    /// restaurants never label a dish with one. Unique per tenant *when present*: the
    /// index is filtered, so any number of products may have none.
    /// </summary>
    public string? Sku { get; private set; }
    public string Name { get; private set; } = null!;
    public string? Description { get; private set; }
    public string? Barcode { get; private set; }
    public Money BasePrice { get; private set; }
    public Money? CostPrice { get; private set; }
    public ProductType Type { get; private set; }
    public string? ImageUrl { get; private set; }
    public string? HsnCode { get; private set; }
    public decimal? ReorderPoint { get; private set; }
    public decimal? Weight { get; private set; }
    public bool IsTaxable { get; private set; }
    public bool IsSold { get; private set; }
    public bool IsPurchased { get; private set; }
    public bool IsActive { get; private set; }
    public bool IsAvailable { get; private set; }
    public bool IsStockTracked { get; private set; }

    // When MergeItem is false the POS adds a new line every time the item is rung up
    // (think custom-modifiers / chef's specials / kebabs where each one is a separate
    // ticket entry even with identical price). Default true matches legacy behaviour.
    public bool MergeItem { get; private set; } = true;

    // KOT routing — a product can land on either kitchen printer, both, or neither
    // (front-of-house items like bottled water typically print on neither).
    public bool PrintOnKot1 { get; private set; }
    public bool PrintOnKot2 { get; private set; }

    /// <summary>
    /// Whether this item may still be sold once stock reaches zero. True by default —
    /// a rush where nobody had time to key in the delivery must never stop the till.
    /// Turn it off for items worth protecting (expensive cuts, alcohol), and the POS
    /// refuses the line instead of quietly going negative.
    /// Only meaningful when <see cref="IsStockTracked"/> is true, or when the product is
    /// made from ingredients that are.
    /// </summary>
    public bool AllowNegativeStock { get; private set; } = true;

    /// <summary>
    /// True (the default) means the product is sold at every outlet. When false, the
    /// branches it IS sold at are listed in <see cref="ProductBranch"/>.
    ///
    /// Modelled as a flag plus an opt-in list rather than a row per branch so that
    /// opening a new outlet doesn't silently hide the whole catalogue from it.
    /// </summary>
    public bool IsAvailableAtAllBranches { get; private set; } = true;

    private Product() { }

    public Product(
        Guid id,
        Guid tenantId,
        Guid categoryId,
        Guid unitId,
        string? sku,
        string name,
        Money basePrice)
    {
        Id = id;
        TenantId = tenantId;
        CategoryId = categoryId;
        UnitId = unitId;
        Sku = sku;
        Name = name;
        BasePrice = basePrice;
        Type = ProductType.Goods;
        IsTaxable = true;
        IsSold = true;
        IsPurchased = true;
        IsActive = true;
        IsAvailable = true;
        IsStockTracked = false;
    }

    public void Update(
        Guid categoryId,
        Guid unitId,
        string? sku,
        string name,
        string? description,
        string? barcode,
        Money basePrice,
        bool isStockTracked)
    {
        CategoryId = categoryId;
        UnitId = unitId;
        Sku = sku;
        Name = name;
        Description = description;
        Barcode = barcode;
        BasePrice = basePrice;
        IsStockTracked = isStockTracked;
    }

    public void SetMergeItem(bool merge) => MergeItem = merge;
    public void SetAllowNegativeStock(bool allow) => AllowNegativeStock = allow;
    public void SetKotPrinters(bool printOnKot1, bool printOnKot2)
    {
        PrintOnKot1 = printOnKot1;
        PrintOnKot2 = printOnKot2;
    }
    /// <summary>
    /// Change the selling price on its own. The currency is fixed at creation and follows
    /// the tenant, so only the amount moves — a price in another currency would silently
    /// break every order line that snapshots this.
    /// </summary>
    public void SetBasePrice(decimal amount)
    {
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount), "Price cannot be negative.");
        BasePrice = BasePrice with { Amount = amount };
    }

    public void SetCostPrice(Money? costPrice) => CostPrice = costPrice;
    public void SetBrand(Guid? brandId) => BrandId = brandId;
    public void SetTaxRate(Guid? taxRateId) => TaxRateId = taxRateId;
    public void SetType(ProductType type) => Type = type;
    public void SetImage(string? imageUrl) => ImageUrl = imageUrl;
    public void SetHsnCode(string? hsnCode) => HsnCode = hsnCode;
    public void SetReorderPoint(decimal? reorderPoint) => ReorderPoint = reorderPoint;
    public void SetWeight(decimal? weight) => Weight = weight;
    public void SetTaxable(bool taxable) => IsTaxable = taxable;
    public void SetSoldPurchased(bool isSold, bool isPurchased)
    {
        IsSold = isSold;
        IsPurchased = isPurchased;
    }
    public void SetStockTracked(bool tracked) => IsStockTracked = tracked;
    public void SetAvailability(bool available) => IsAvailable = available;

    /// <summary>
    /// Restrict the product to specific outlets, or (true) sell it everywhere. The
    /// caller owns the <see cref="ProductBranch"/> rows themselves.
    /// </summary>
    public void SetBranchScope(bool availableEverywhere) => IsAvailableAtAllBranches = availableEverywhere;
    public void Deactivate() => IsActive = false;
    public void Activate() => IsActive = true;
}
