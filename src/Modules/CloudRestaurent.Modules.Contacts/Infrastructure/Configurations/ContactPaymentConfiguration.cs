using CloudRestaurent.Modules.Contacts.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CloudRestaurent.Modules.Contacts.Infrastructure.Configurations;

public sealed class ContactPaymentConfiguration : IEntityTypeConfiguration<ContactPayment>
{
    public void Configure(EntityTypeBuilder<ContactPayment> builder)
    {
        builder.ToTable("ContactPayments");
        builder.HasKey(p => p.Id);

        builder.Property(p => p.Number).HasMaxLength(20).IsRequired();
        builder.Property(p => p.Direction).HasConversion<int>();
        builder.Property(p => p.Method).HasConversion<int>();
        builder.Property(p => p.Reference).HasMaxLength(120);
        builder.Property(p => p.Notes).HasMaxLength(1000);
        builder.Property(p => p.AllocatedAmount).HasPrecision(18, 4);

        builder.ComplexProperty(p => p.Amount, money =>
        {
            money.Property(m => m.Amount)
                .HasColumnName("Amount")
                .HasPrecision(18, 4)
                .IsRequired();
            money.Property(m => m.Currency)
                .HasColumnName("Currency")
                .HasMaxLength(3)
                .IsRequired();
        });

        // Tenant leads every index, per the multi-tenancy rule in CLAUDE.md.
        builder.HasIndex(p => new { p.TenantId, p.Number }).IsUnique();
        builder.HasIndex(p => new { p.TenantId, p.ContactId, p.Direction });
        builder.HasIndex(p => new { p.TenantId, p.PaidOn });
    }
}
