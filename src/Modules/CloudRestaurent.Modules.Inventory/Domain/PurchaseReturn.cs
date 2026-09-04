using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Inventory.Domain;

/// <summary>
/// Goods sent back to a supplier — short-dated, damaged, wrong item, over-delivered.
///
/// Recorded as a single completed act rather than a workflow: unlike a purchase order,
/// which is a promise that gets fulfilled over time, a return is entered once the crate
/// is already on the supplier's van. There is nothing to receive later.
///
/// Two things follow from a return, and both are the exact reverse of a goods receipt:
/// the stock leaves the branch, and the supplier owes us the value back. The second is
/// settled as a credit note against their open bills rather than as cash, because no
/// money changed hands.
/// </summary>
public class PurchaseReturn : AuditableEntity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid BranchId { get; private set; }
    public Guid SupplierId { get; private set; }

    /// <summary>The receipt this went back against, when the user returned from a known PO.</summary>
    public Guid? PurchaseOrderId { get; private set; }

    public string Number { get; private set; } = null!;
    public string Currency { get; private set; } = null!;
    public DateOnly ReturnedOn { get; private set; }

    /// <summary>Supplier's own credit-note or RMA reference, when they issued one.</summary>
    public string? Reference { get; private set; }
    public string? Reason { get; private set; }

    public decimal TotalAmount { get; private set; }

    /// <summary>
    /// How much of the value was absorbed by the supplier's open bills. A return worth
    /// more than everything currently owed leaves the remainder sitting as credit — it is
    /// recorded rather than discarded so the difference is visible instead of vanishing.
    /// </summary>
    public decimal AllocatedAmount { get; private set; }

    private readonly List<PurchaseReturnLine> _lines = new();
    public IReadOnlyCollection<PurchaseReturnLine> Lines => _lines;

    private PurchaseReturn() { }

    public PurchaseReturn(
        Guid id, Guid tenantId, Guid branchId, Guid supplierId, Guid? purchaseOrderId,
        string number, string currency, DateOnly returnedOn, string? reference, string? reason)
    {
        Id = id;
        TenantId = tenantId;
        BranchId = branchId;
        SupplierId = supplierId;
        PurchaseOrderId = purchaseOrderId;
        Number = number;
        Currency = currency;
        ReturnedOn = returnedOn;
        Reference = reference;
        Reason = reason;
    }

    public void AddLine(PurchaseReturnLine line)
    {
        _lines.Add(line);
        TotalAmount += line.LineTotal;
    }

    public void RecordAllocation(decimal amount)
    {
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
        AllocatedAmount = amount;
    }

    /// <summary>Value the supplier still owes us that no open bill could absorb.</summary>
    public decimal UnallocatedAmount() => Math.Max(0, TotalAmount - AllocatedAmount);
}

public class PurchaseReturnLine : Entity<Guid>
{
    public Guid PurchaseReturnId { get; private set; }
    public Guid ProductId { get; private set; }

    /// <summary>Unit the quantity was entered in — may differ from the product's own unit.</summary>
    public Guid UnitId { get; private set; }
    public decimal Quantity { get; private set; }

    /// <summary>Same quantity converted to the product's unit, which is what stock moves in.</summary>
    public decimal QuantityInProductUnit { get; private set; }

    public decimal UnitCost { get; private set; }
    public decimal LineTotal { get; private set; }

    private PurchaseReturnLine() { }

    public PurchaseReturnLine(
        Guid id, Guid purchaseReturnId, Guid productId, Guid unitId,
        decimal quantity, decimal quantityInProductUnit, decimal unitCost)
    {
        if (quantity <= 0) throw new ArgumentOutOfRangeException(nameof(quantity));
        Id = id;
        PurchaseReturnId = purchaseReturnId;
        ProductId = productId;
        UnitId = unitId;
        Quantity = quantity;
        QuantityInProductUnit = quantityInProductUnit;
        UnitCost = unitCost;
        LineTotal = quantity * unitCost;
    }
}
