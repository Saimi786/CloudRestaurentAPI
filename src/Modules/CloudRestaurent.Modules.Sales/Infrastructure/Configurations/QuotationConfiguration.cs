using CloudRestaurent.Modules.Sales.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Infrastructure.Persistence.Configurations;

public sealed class QuotationConfiguration : IEntityTypeConfiguration<Quotation>
{
    public void Configure(EntityTypeBuilder<Quotation> builder)
    {
        builder.ToTable("Quotations");
        builder.HasKey(q => q.Id);

        builder.Property(q => q.Number).HasMaxLength(50).IsRequired();
        builder.Property(q => q.Status).HasConversion<int>();
        builder.Property(q => q.Currency).HasMaxLength(3).IsRequired();
        builder.Property(q => q.Notes).HasMaxLength(2000);
        builder.Property(q => q.SubtotalAmount).HasPrecision(18, 4);
        builder.Property(q => q.TaxAmount).HasPrecision(18, 4);
        builder.Property(q => q.DiscountAmount).HasPrecision(18, 4);
        builder.Property(q => q.GrandTotalAmount).HasPrecision(18, 4);

        builder.HasIndex(q => new { q.TenantId, q.Number }).IsUnique();
        builder.HasIndex(q => new { q.TenantId, q.BranchId, q.Status });
        builder.HasIndex(q => new { q.TenantId, q.CustomerId });
    }
}

public sealed class QuotationLineConfiguration : IEntityTypeConfiguration<QuotationLine>
{
    public void Configure(EntityTypeBuilder<QuotationLine> builder)
    {
        builder.ToTable("QuotationLines");
        builder.HasKey(l => l.Id);

        builder.Property(l => l.ProductName).HasMaxLength(200).IsRequired();
        builder.Property(l => l.ProductSku).HasMaxLength(50).IsRequired();
        builder.Property(l => l.Quantity).HasPrecision(18, 6);
        builder.Property(l => l.UnitPrice).HasPrecision(18, 4);
        builder.Property(l => l.TaxRatePercentage).HasPrecision(5, 2);
        builder.Property(l => l.LineSubtotal).HasPrecision(18, 4);
        builder.Property(l => l.TaxAmount).HasPrecision(18, 4);
        builder.Property(l => l.LineGrandTotal).HasPrecision(18, 4);
        builder.Property(l => l.Notes).HasMaxLength(500);

        builder.HasIndex(l => l.QuotationId);
        builder.HasIndex(l => l.ProductId);

        // Lines are read and replaced as a set by the handlers, so there is no navigation
        // on the aggregate — only the constraint that they can't outlive their quotation.
        builder.HasOne<Quotation>()
            .WithMany()
            .HasForeignKey(l => l.QuotationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
