using CloudRestaurent.Modules.Inventory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Infrastructure.Persistence.Configurations;

public sealed class PurchaseReturnConfiguration : IEntityTypeConfiguration<PurchaseReturn>
{
    public void Configure(EntityTypeBuilder<PurchaseReturn> builder)
    {
        builder.ToTable("PurchaseReturns");
        builder.HasKey(r => r.Id);

        builder.Property(r => r.Number).HasMaxLength(40).IsRequired();
        builder.Property(r => r.Currency).HasMaxLength(3).IsRequired();
        builder.Property(r => r.Reference).HasMaxLength(100);
        builder.Property(r => r.Reason).HasMaxLength(1000);
        builder.Property(r => r.TotalAmount).HasPrecision(18, 2);
        builder.Property(r => r.AllocatedAmount).HasPrecision(18, 2);

        builder.HasIndex(r => new { r.TenantId, r.Number }).IsUnique();
        builder.HasIndex(r => new { r.TenantId, r.BranchId, r.ReturnedOn });
        builder.HasIndex(r => new { r.TenantId, r.SupplierId });

        builder.Metadata
            .FindNavigation(nameof(PurchaseReturn.Lines))!
            .SetPropertyAccessMode(PropertyAccessMode.Field);

        builder.HasMany(r => r.Lines)
            .WithOne()
            .HasForeignKey(l => l.PurchaseReturnId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class PurchaseReturnLineConfiguration : IEntityTypeConfiguration<PurchaseReturnLine>
{
    public void Configure(EntityTypeBuilder<PurchaseReturnLine> builder)
    {
        builder.ToTable("PurchaseReturnLines");
        builder.HasKey(l => l.Id);

        builder.Property(l => l.Quantity).HasPrecision(18, 6);
        builder.Property(l => l.QuantityInProductUnit).HasPrecision(18, 6);
        builder.Property(l => l.UnitCost).HasPrecision(18, 4);
        builder.Property(l => l.LineTotal).HasPrecision(18, 2);

        builder.HasIndex(l => l.PurchaseReturnId);
        builder.HasIndex(l => l.ProductId);
    }
}
