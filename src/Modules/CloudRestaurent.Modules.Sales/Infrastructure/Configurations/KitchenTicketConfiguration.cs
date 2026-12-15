using CloudRestaurent.Modules.Restaurant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Infrastructure.Persistence.Configurations;

public sealed class KitchenTicketConfiguration : IEntityTypeConfiguration<KitchenTicket>
{
    public void Configure(EntityTypeBuilder<KitchenTicket> builder)
    {
        builder.ToTable("KitchenTickets");
        builder.HasKey(t => t.Id);

        builder.Property(t => t.Status).HasConversion<int>();
        builder.Property(t => t.BumpedStationsRaw).HasMaxLength(2000);

        builder.HasIndex(t => new { t.TenantId, t.BranchId, t.Status });
        builder.HasIndex(t => new { t.OrderId, t.Sequence });
        builder.HasIndex(t => t.OpenedAt);
    }
}

public sealed class KitchenTicketLineConfiguration : IEntityTypeConfiguration<KitchenTicketLine>
{
    public void Configure(EntityTypeBuilder<KitchenTicketLine> builder)
    {
        builder.ToTable("KitchenTicketLines");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.ProductName).HasMaxLength(200).IsRequired();
        builder.Property(l => l.Quantity).HasPrecision(18, 6);
        builder.Property(l => l.Modifiers).HasMaxLength(2000);
        builder.Property(l => l.Notes).HasMaxLength(500);
        builder.HasOne<KitchenTicket>().WithMany().HasForeignKey(l => l.KitchenTicketId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(l => new { l.TenantId, l.KitchenTicketId });
    }
}
