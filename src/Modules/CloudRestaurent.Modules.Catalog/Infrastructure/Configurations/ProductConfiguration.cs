using CloudRestaurent.Modules.Catalog.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Infrastructure.Persistence.Configurations;

public sealed class ProductConfiguration : IEntityTypeConfiguration<Product>
{
    public void Configure(EntityTypeBuilder<Product> builder)
    {
        builder.ToTable("Products");

        // Defaults to true at the database level, not just in the C# constructor: a
        // migration adding this column must leave every existing product sold
        // everywhere, or the whole catalogue would vanish from every branch at once.
        builder.Property(p => p.IsAvailableAtAllBranches)
            .HasDefaultValue(true);
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Sku).HasMaxLength(50);
        builder.Property(p => p.Name).HasMaxLength(200).IsRequired();
        builder.Property(p => p.Description).HasMaxLength(2000);
        builder.Property(p => p.Barcode).HasMaxLength(100);
        builder.Property(p => p.ImageUrl).HasMaxLength(500);
        builder.Property(p => p.HsnCode).HasMaxLength(50);
        builder.Property(p => p.ReorderPoint).HasPrecision(18, 4);
        builder.Property(p => p.Weight).HasPrecision(18, 4);
        builder.Property(p => p.Type).HasConversion<int>();

        // Defaults true so the migration back-fills every existing product as
        // "sellable at zero stock" — turning the block on for everyone at once would
        // stop sales mid-service.
        builder.Property(p => p.AllowNegativeStock).HasDefaultValue(true);

        // Filtered: SKU is optional, so many products may have none — but any SKU that
        // does exist must be unique within the tenant. Without the filter, SQL Server would
        // treat a second NULL as a duplicate.
        builder.HasIndex(p => new { p.TenantId, p.Sku }).IsUnique()
            .HasFilter("[Sku] IS NOT NULL");
        builder.HasIndex(p => p.Barcode);
        builder.HasIndex(p => p.CategoryId);
        builder.HasIndex(p => p.UnitId);
        builder.HasIndex(p => p.BrandId);
        builder.HasIndex(p => p.TaxRateId);

        builder.ComplexProperty(p => p.BasePrice, money =>
        {
            money.Property(m => m.Amount)
                .HasColumnName("BasePriceAmount")
                .HasPrecision(18, 4)
                .IsRequired();
            money.Property(m => m.Currency)
                .HasColumnName("BasePriceCurrency")
                .HasMaxLength(3)
                .IsRequired();
        });

        // CostPrice is optional (Money?). EF Core 8+ supports complex properties on
        // nullable struct types only when wired as ComplexProperty with all sub-properties
        // mapped to nullable columns. Easier: keep as required complex with default zero,
        // and surface "no cost tracked" via a sentinel currency check at the read layer.
        // For now: split into discrete columns to keep the optional semantics clean.
        builder.Property<decimal?>("CostPriceAmount").HasPrecision(18, 4);
        builder.Property<string?>("CostPriceCurrency").HasMaxLength(3);
        builder.Ignore(p => p.CostPrice);
    }
}
