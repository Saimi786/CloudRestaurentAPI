using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Sales.Domain;

public enum OnlineOrderRequestStatus
{
    Pending  = 0,
    Accepted = 1,
    Rejected = 2
}

/// <summary>
/// What a guest asked for from the public menu. It is deliberately not an order: anyone
/// with the link can send one, so nothing reaches the kitchen, stock or the books until a
/// member of staff accepts it — at which point a real order is built through the same
/// commands the till uses.
/// </summary>
public class OnlineOrderRequest : AuditableEntity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid BranchId { get; private set; }
    public Guid? TableId { get; private set; }
    public string? TableCode { get; private set; }
    public OrderType Type { get; private set; }

    public string GuestName { get; private set; } = null!;
    public string? Phone { get; private set; }
    public string? Address { get; private set; }
    public string? Notes { get; private set; }

    public string Currency { get; private set; } = null!;
    /// <summary>Menu prices at the time of asking; the order is priced afresh on acceptance.</summary>
    public decimal EstimatedTotal { get; private set; }

    public OnlineOrderRequestStatus Status { get; private set; }
    public Guid? OrderId { get; private set; }
    public string? OrderNumber { get; private set; }
    public string? RejectionReason { get; private set; }
    public DateTimeOffset? DecidedAt { get; private set; }

    private OnlineOrderRequest() { }

    public OnlineOrderRequest(
        Guid id, Guid tenantId, Guid branchId, Guid? tableId, string? tableCode, OrderType type,
        string guestName, string? phone, string? address, string? notes,
        string currency, decimal estimatedTotal)
    {
        Id = id;
        TenantId = tenantId;
        BranchId = branchId;
        TableId = tableId;
        TableCode = tableCode;
        Type = type;
        GuestName = guestName.Trim();
        Phone = Clean(phone);
        Address = Clean(address);
        Notes = Clean(notes);
        Currency = currency;
        EstimatedTotal = estimatedTotal;
        Status = OnlineOrderRequestStatus.Pending;
    }

    public void Accept(Guid orderId, string? orderNumber)
    {
        EnsurePending();
        Status = OnlineOrderRequestStatus.Accepted;
        OrderId = orderId;
        OrderNumber = orderNumber;
        DecidedAt = DateTimeOffset.UtcNow;
    }

    public void Reject(string? reason)
    {
        EnsurePending();
        Status = OnlineOrderRequestStatus.Rejected;
        RejectionReason = Clean(reason);
        DecidedAt = DateTimeOffset.UtcNow;
    }

    private void EnsurePending()
    {
        if (Status != OnlineOrderRequestStatus.Pending)
            throw new InvalidOperationException($"This request was already {Status.ToString().ToLowerInvariant()}.");
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public class OnlineOrderRequestLine : Entity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid RequestId { get; private set; }
    public Guid ProductId { get; private set; }
    public string ProductName { get; private set; } = null!;
    public decimal Quantity { get; private set; }
    public decimal UnitPrice { get; private set; }
    public string? Notes { get; private set; }
    public int SortOrder { get; private set; }

    private OnlineOrderRequestLine() { }

    public OnlineOrderRequestLine(
        Guid id, Guid tenantId, Guid requestId, Guid productId, string productName,
        decimal quantity, decimal unitPrice, string? notes, int sortOrder)
    {
        Id = id;
        TenantId = tenantId;
        RequestId = requestId;
        ProductId = productId;
        ProductName = productName;
        Quantity = quantity;
        UnitPrice = unitPrice;
        Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        SortOrder = sortOrder;
    }
}
