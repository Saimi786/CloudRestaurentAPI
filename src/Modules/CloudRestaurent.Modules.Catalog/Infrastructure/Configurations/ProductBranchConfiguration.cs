using CloudRestaurent.Modules.Catalog.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Modules.Catalog.Infrastructure.Configurations;

public sealed class ProductBranchConfiguration : IEntityTypeConfiguration<ProductBranch>
{
    public void Configure(EntityTypeBuilder<ProductBranch> builder)
    {
        builder.ToTable("ProductBranches");
        builder.HasKey(x => x.Id);

        // Tenant leads every index, per the multi-tenancy rule in CLAUDE.md.
        builder.HasIndex(x => new { x.TenantId, x.ProductId, x.BranchId }).IsUnique();
        builder.HasIndex(x => new { x.TenantId, x.BranchId });

        builder.HasOne<Product>()
            .WithMany()
            .HasForeignKey(x => x.ProductId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
