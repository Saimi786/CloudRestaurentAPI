using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Catalog.Domain;

/// <summary>
/// One row per scannable code attached to a Product. A single product can have
/// many barcodes (case + single + supplier-printed sticker), and exactly one of
/// them is flagged primary — that's the one that lands on receipts and labels.
///
/// Tenant-scoped so two tenants can independently use the same EAN without
/// colliding (e.g. two restaurants both selling "Coke 330ml").
/// </summary>
public sealed class ProductBarcode : Entity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid ProductId { get; private set; }
    public string Code { get; private set; } = null!;
    public bool IsPrimary { get; private set; }

    private ProductBarcode() { }

    public ProductBarcode(Guid id, Guid tenantId, Guid productId, string code, bool isPrimary)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("Barcode cannot be empty.", nameof(code));

        Id = id;
        TenantId = tenantId;
        ProductId = productId;
        Code = code.Trim();
        IsPrimary = isPrimary;
    }

    public void MarkPrimary() => IsPrimary = true;
    public void UnmarkPrimary() => IsPrimary = false;
}
