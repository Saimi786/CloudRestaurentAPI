using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Catalog.Domain;

/// <summary>
/// One row per (product, branch) the product is sold at — UltimatePOS's "applicable
/// locations" on a product.
///
/// Rows only exist when a product is restricted. A product with
/// <see cref="Product.IsAvailableAtAllBranches"/> set carries none, so opening a new
/// outlet doesn't require back-filling a row for every item in the catalogue, and the
/// existing catalogue keeps working unchanged.
/// </summary>
public sealed class ProductBranch : Entity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid ProductId { get; private set; }
    public Guid BranchId { get; private set; }

    private ProductBranch() { }

    public ProductBranch(Guid id, Guid tenantId, Guid productId, Guid branchId)
    {
        Id = id;
        TenantId = tenantId;
        ProductId = productId;
        BranchId = branchId;
    }
}
