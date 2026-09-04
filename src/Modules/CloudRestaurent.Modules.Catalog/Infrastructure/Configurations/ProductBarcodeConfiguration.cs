using CloudRestaurent.Modules.Catalog.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Modules.Catalog.Infrastructure.Configurations;

public sealed class ProductBarcodeConfiguration : IEntityTypeConfiguration<ProductBarcode>
{
    public void Configure(EntityTypeBuilder<ProductBarcode> builder)
    {
        builder.ToTable("ProductBarcodes");
        builder.HasKey(b => b.Id);

        builder.Property(b => b.Code).HasMaxLength(100).IsRequired();

        // A single barcode value is unique within a tenant — two tenants may
        // independently use the same EAN, but inside one tenant a scan must
        // resolve to exactly one product.
        builder.HasIndex(b => new { b.TenantId, b.Code }).IsUnique();

        // The POS lookup path is "scan code -> product". Compound index above
        // already covers it; this one helps "list all codes for product X".
        builder.HasIndex(b => new { b.TenantId, b.ProductId });

        // FK with cascade — barcodes are owned by the product, deleting the
        // product orphans them, so we tear them down with it.
        builder.HasOne<Product>()
            .WithMany()
            .HasForeignKey(b => b.ProductId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
