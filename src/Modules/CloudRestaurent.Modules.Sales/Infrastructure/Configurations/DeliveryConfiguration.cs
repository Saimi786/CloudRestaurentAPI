using CloudRestaurent.Modules.Sales.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Infrastructure.Persistence.Configurations;

public sealed class DeliveryConfiguration : IEntityTypeConfiguration<Delivery>
{
    public void Configure(EntityTypeBuilder<Delivery> builder)
    {
        builder.ToTable("Deliveries");
        builder.HasKey(d => d.Id);

        builder.Property(d => d.Address).HasMaxLength(500).IsRequired();
        builder.Property(d => d.ContactName).HasMaxLength(200);
        builder.Property(d => d.ContactPhone).HasMaxLength(30);
        builder.Property(d => d.Notes).HasMaxLength(500);
        builder.Property(d => d.RiderName).HasMaxLength(200);
        builder.Property(d => d.FailureReason).HasMaxLength(300);
        builder.Property(d => d.Status).HasConversion<int>();
        builder.Ignore(d => d.IsActive);

        builder.HasIndex(d => d.OrderId).IsUnique();
        // The dispatch board reads one branch's live deliveries; a rider reads their own.
        builder.HasIndex(d => new { d.TenantId, d.BranchId, d.Status });
        builder.HasIndex(d => new { d.TenantId, d.RiderId, d.Status });

        builder.HasOne<Order>()
            .WithOne()
            .HasForeignKey<Delivery>(d => d.OrderId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
