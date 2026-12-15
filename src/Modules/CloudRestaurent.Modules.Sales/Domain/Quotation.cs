using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Sales.Domain;

public enum QuotationStatus
{
    Open      = 0,
    Converted = 1,
    Cancelled = 2
}

/// <summary>
/// A priced offer to a customer that hasn't become a sale yet — catering for an event, a
/// bulk order, a trade customer asking "how much for forty?".
///
/// Deliberately not an Order in a "quote" status. An order takes a sale number, opens a
/// kitchen ticket and occupies the till; a quotation does none of that and most are never
/// accepted. It becomes an order only when converted, and the prices it carried go with it.
/// </summary>
public class Quotation : AuditableEntity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid BranchId { get; private set; }
    public Guid? CustomerId { get; private set; }

    public string Number { get; private set; } = null!;
    public QuotationStatus Status { get; private set; }
    public string Currency { get; private set; } = null!;

    /// <summary>Last day the quoted prices are honoured. Null means no stated expiry.</summary>
    public DateOnly? ValidUntil { get; private set; }
    public string? Notes { get; private set; }

    public decimal SubtotalAmount { get; private set; }
    public decimal TaxAmount { get; private set; }
    public decimal DiscountAmount { get; private set; }
    public decimal GrandTotalAmount { get; private set; }

    /// <summary>The sale this turned into, once converted.</summary>
    public Guid? ConvertedOrderId { get; private set; }
    public DateTimeOffset? ConvertedAt { get; private set; }

    private Quotation() { }

    public Quotation(Guid id, Guid tenantId, Guid branchId, string number, string currency)
    {
        Id = id;
        TenantId = tenantId;
        BranchId = branchId;
        Number = number;
        Currency = currency;
        Status = QuotationStatus.Open;
    }

    public void SetDetails(Guid? customerId, DateOnly? validUntil, string? notes)
    {
        EnsureOpen();
        CustomerId = customerId;
        ValidUntil = validUntil;
        Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
    }

    /// <summary>Recalculate the header from the complete set of lines plus the header discount.</summary>
    public void SetTotals(IEnumerable<QuotationLine> lines, decimal discountAmount)
    {
        EnsureOpen();
        if (discountAmount < 0) throw new ArgumentOutOfRangeException(nameof(discountAmount));

        decimal sub = 0, tax = 0;
        foreach (var l in lines)
        {
            sub += l.LineSubtotal;
            tax += l.TaxAmount;
        }
        if (discountAmount > sub + tax)
            throw new InvalidOperationException(
                $"Discount {discountAmount:0.00} exceeds the quotation total {sub + tax:0.00}.");

        SubtotalAmount = sub;
        TaxAmount = tax;
        DiscountAmount = discountAmount;
        GrandTotalAmount = sub + tax - discountAmount;
    }

    public bool IsExpired(DateOnly today) =>
        Status == QuotationStatus.Open && ValidUntil is { } until && until < today;

    public void MarkConverted(Guid orderId)
    {
        EnsureOpen();
        Status = QuotationStatus.Converted;
        ConvertedOrderId = orderId;
        ConvertedAt = DateTimeOffset.UtcNow;
    }

    public void Cancel()
    {
        EnsureOpen();
        Status = QuotationStatus.Cancelled;
    }

    private void EnsureOpen()
    {
        if (Status != QuotationStatus.Open)
            throw new InvalidOperationException(
                $"Quotation is {Status}; only open quotations can be changed.");
    }
}

public class QuotationLine : Entity<Guid>
{
    public Guid QuotationId { get; private set; }
    public Guid ProductId { get; private set; }
    public string ProductName { get; private set; } = null!;   // snapshot, like an order line
    public string ProductSku { get; private set; } = null!;
    public int SortOrder { get; private set; }

    public decimal Quantity { get; private set; }

    /// <summary>The price offered per unit, in the quotation's currency. Honoured on conversion.</summary>
    public decimal UnitPrice { get; private set; }

    public Guid? TaxRateId { get; private set; }
    public decimal TaxRatePercentage { get; private set; }

    public decimal LineSubtotal { get; private set; }
    public decimal TaxAmount { get; private set; }
    public decimal LineGrandTotal { get; private set; }
    public string? Notes { get; private set; }

    private QuotationLine() { }

    public QuotationLine(
        Guid id, Guid quotationId, int sortOrder,
        Guid productId, string productSku, string productName,
        decimal quantity, decimal unitPrice,
        Guid? taxRateId, decimal taxRatePercentage, string? notes)
    {
        if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be > 0.");
        if (unitPrice < 0) throw new ArgumentOutOfRangeException(nameof(unitPrice), "Price cannot be negative.");

        Id = id;
        QuotationId = quotationId;
        SortOrder = sortOrder;
        ProductId = productId;
        ProductSku = productSku;
        ProductName = productName;
        Quantity = quantity;
        UnitPrice = unitPrice;
        TaxRateId = taxRateId;
        TaxRatePercentage = taxRatePercentage;
        Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();

        // Same rounding as OrderLine.SnapshotTotals, so a quote and the sale it becomes agree.
        LineSubtotal = Math.Round(unitPrice * quantity, 4, MidpointRounding.AwayFromZero);
        TaxAmount = Math.Round(LineSubtotal * taxRatePercentage / 100m, 4, MidpointRounding.AwayFromZero);
        LineGrandTotal = LineSubtotal + TaxAmount;
    }
}
