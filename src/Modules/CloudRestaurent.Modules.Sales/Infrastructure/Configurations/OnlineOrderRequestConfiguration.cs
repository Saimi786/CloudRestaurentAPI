using CloudRestaurent.Modules.Sales.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Infrastructure.Persistence.Configurations;

public sealed class OnlineOrderRequestConfiguration : IEntityTypeConfiguration<OnlineOrderRequest>
{
    public void Configure(EntityTypeBuilder<OnlineOrderRequest> builder)
    {
        builder.ToTable("OnlineOrderRequests");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.TableCode).HasMaxLength(30);
        builder.Property(r => r.GuestName).HasMaxLength(100).IsRequired();
        builder.Property(r => r.Phone).HasMaxLength(30);
        builder.Property(r => r.Address).HasMaxLength(500);
        builder.Property(r => r.Notes).HasMaxLength(300);
        builder.Property(r => r.Currency).HasMaxLength(3).IsRequired();
        builder.Property(r => r.EstimatedTotal).HasPrecision(18, 4);
        builder.Property(r => r.OrderNumber).HasMaxLength(40);
        builder.Property(r => r.RejectionReason).HasMaxLength(200);
        builder.Property(r => r.Status).HasConversion<int>();
        builder.Property(r => r.Type).HasConversion<int>();
        builder.HasIndex(r => new { r.TenantId, r.BranchId, r.Status, r.CreatedAt });
    }
}

public sealed class OnlineOrderRequestLineConfiguration : IEntityTypeConfiguration<OnlineOrderRequestLine>
{
    public void Configure(EntityTypeBuilder<OnlineOrderRequestLine> builder)
    {
        builder.ToTable("OnlineOrderRequestLines");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.ProductName).HasMaxLength(200).IsRequired();
        builder.Property(l => l.Quantity).HasPrecision(18, 4);
        builder.Property(l => l.UnitPrice).HasPrecision(18, 4);
        builder.Property(l => l.Notes).HasMaxLength(200);
        builder.HasIndex(l => l.RequestId);
        builder.HasOne<OnlineOrderRequest>()
            .WithMany()
            .HasForeignKey(l => l.RequestId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
