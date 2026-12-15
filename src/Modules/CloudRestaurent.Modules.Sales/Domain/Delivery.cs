using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Sales.Domain;

public enum DeliveryStatus
{
    Pending        = 0,
    Assigned       = 1,
    OutForDelivery = 2,
    Delivered      = 3,
    Failed         = 4
}

/// <summary>
/// Where a delivery order is going and who is taking it. Kept beside the order rather
/// than on it: most orders are never delivered, and the journey has a life of its own —
/// it is assigned, picked up and handed over after the kitchen and the till have finished
/// with the order. One per order.
/// </summary>
public class Delivery : AuditableEntity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid OrderId { get; private set; }
    public Guid BranchId { get; private set; }

    public string Address { get; private set; } = null!;
    public string? ContactName { get; private set; }
    public string? ContactPhone { get; private set; }
    public string? Notes { get; private set; }

    public DeliveryStatus Status { get; private set; }

    /// <summary>Name is snapshotted so history still reads right after the account changes.</summary>
    public Guid? RiderId { get; private set; }
    public string? RiderName { get; private set; }

    public DateTimeOffset? AssignedAt { get; private set; }
    public DateTimeOffset? PickedUpAt { get; private set; }
    public DateTimeOffset? DeliveredAt { get; private set; }
    public string? FailureReason { get; private set; }

    private Delivery() { }

    public Delivery(Guid id, Guid tenantId, Guid orderId, Guid branchId)
    {
        Id = id;
        TenantId = tenantId;
        OrderId = orderId;
        BranchId = branchId;
        Status = DeliveryStatus.Pending;
    }

    /// <summary>Still on its way, or waiting to be.</summary>
    public bool IsActive => Status is DeliveryStatus.Pending or DeliveryStatus.Assigned or DeliveryStatus.OutForDelivery;

    public void SetDetails(string address, string? contactName, string? contactPhone, string? notes)
    {
        if (Status == DeliveryStatus.Delivered)
            throw new InvalidOperationException("This order has already been delivered.");
        if (string.IsNullOrWhiteSpace(address))
            throw new ArgumentException("A delivery needs an address.", nameof(address));

        Address = address.Trim();
        ContactName = Clean(contactName);
        ContactPhone = Clean(contactPhone);
        Notes = Clean(notes);
    }

    /// <summary>Give it to a rider, hand it to a different one, or (null) take it back.</summary>
    public void AssignRider(Guid? riderId, string? riderName)
    {
        if (Status is not (DeliveryStatus.Pending or DeliveryStatus.Assigned))
            throw new InvalidOperationException(
                $"Delivery is {Status}; the rider can only be changed before it leaves.");

        RiderId = riderId;
        RiderName = riderId is null ? null : riderName;
        Status = riderId is null ? DeliveryStatus.Pending : DeliveryStatus.Assigned;
        AssignedAt = riderId is null ? null : DateTimeOffset.UtcNow;
    }

    public void PickUp()
    {
        if (Status != DeliveryStatus.Assigned)
            throw new InvalidOperationException(
                Status == DeliveryStatus.Pending
                    ? "Assign a rider before sending this out."
                    : $"Delivery is {Status} and can't be sent out.");
        Status = DeliveryStatus.OutForDelivery;
        PickedUpAt = DateTimeOffset.UtcNow;
    }

    public void MarkDelivered()
    {
        if (Status != DeliveryStatus.OutForDelivery)
            throw new InvalidOperationException($"Delivery is {Status}; only one that is out can be delivered.");
        Status = DeliveryStatus.Delivered;
        DeliveredAt = DateTimeOffset.UtcNow;
    }

    public void MarkFailed(string? reason)
    {
        if (Status is not (DeliveryStatus.Assigned or DeliveryStatus.OutForDelivery))
            throw new InvalidOperationException($"Delivery is {Status} and can't be marked as failed.");
        Status = DeliveryStatus.Failed;
        FailureReason = Clean(reason);
    }

    /// <summary>Back to the queue for another attempt, with no rider.</summary>
    public void Retry()
    {
        if (Status != DeliveryStatus.Failed)
            throw new InvalidOperationException($"Delivery is {Status}; only a failed one can be retried.");
        Status = DeliveryStatus.Pending;
        RiderId = null;
        RiderName = null;
        AssignedAt = null;
        PickedUpAt = null;
        FailureReason = null;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
