using CloudRestaurent.Modules.Restaurant.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Infrastructure.Persistence.Configurations;

public sealed class ReservationConfiguration : IEntityTypeConfiguration<Reservation>
{
    public void Configure(EntityTypeBuilder<Reservation> builder)
    {
        builder.ToTable("Reservations");
        builder.HasKey(r => r.Id);

        builder.Property(r => r.GuestName).HasMaxLength(200).IsRequired();
        builder.Property(r => r.Phone).HasMaxLength(30);
        builder.Property(r => r.Notes).HasMaxLength(500);
        builder.Property(r => r.Status).HasConversion<int>();

        builder.Ignore(r => r.EndsAt);
        builder.Ignore(r => r.HoldsTable);

        // The day sheet reads one branch across a time window.
        builder.HasIndex(r => new { r.TenantId, r.BranchId, r.ReservedFor });
        // The clash check reads one table's live bookings.
        builder.HasIndex(r => new { r.TenantId, r.TableId, r.Status });
    }
}
