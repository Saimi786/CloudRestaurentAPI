using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Sales.Domain;

/// <summary>
/// Money returned to a customer against a closed Order. Optional return-lines
/// describe which products to put back in stock (full or partial qty).
/// </summary>
public class Refund : AuditableEntity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid OrderId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid RefundedByUserId { get; private set; }
    public decimal Amount { get; private set; }
    /// <summary>
    /// The part of <see cref="Amount"/> taken off what the customer owes rather than handed
    /// back: goods returned from a credit sale that was never paid for.
    /// </summary>
    public decimal AccountAmount { get; private set; }
    /// <summary>What actually left the till or bank.</summary>
    public decimal PaidOutAmount => Amount - AccountAmount;
    public string Currency { get; private set; } = null!;
    public PaymentMethod Method { get; private set; }
    public string? Reason { get; private set; }
    public DateTimeOffset RefundedAt { get; private set; }

    private readonly List<RefundLine> _lines = new();
    public IReadOnlyCollection<RefundLine> Lines => _lines;

    private Refund() { }

    public Refund(
        Guid id, Guid tenantId, Guid orderId, Guid branchId, Guid refundedByUserId,
        decimal amount, string currency, PaymentMethod method, string? reason,
        decimal accountAmount = 0m)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount), "Refund amount must be > 0.");
        if (accountAmount < 0 || accountAmount > amount) throw new ArgumentOutOfRangeException(nameof(accountAmount));
        Id = id;
        TenantId = tenantId;
        OrderId = orderId;
        BranchId = branchId;
        RefundedByUserId = refundedByUserId;
        Amount = amount;
        AccountAmount = accountAmount;
        Currency = currency;
        Method = method;
        Reason = reason;
        RefundedAt = DateTimeOffset.UtcNow;
    }

    public void AddLine(Guid orderLineId, Guid productId, decimal quantity, bool restock)
    {
        if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
        _lines.Add(new RefundLine(Guid.NewGuid(), Id, orderLineId, productId, quantity, restock));
    }
}

public class RefundLine : Entity<Guid>
{
    public Guid RefundId { get; private set; }
    public Guid OrderLineId { get; private set; }
    public Guid ProductId { get; private set; }
    public decimal Quantity { get; private set; }
    public bool Restock { get; private set; }

    private RefundLine() { }

    public RefundLine(Guid id, Guid refundId, Guid orderLineId, Guid productId, decimal qty, bool restock)
    {
        Id = id;
        RefundId = refundId;
        OrderLineId = orderLineId;
        ProductId = productId;
        Quantity = qty;
        Restock = restock;
    }
}
