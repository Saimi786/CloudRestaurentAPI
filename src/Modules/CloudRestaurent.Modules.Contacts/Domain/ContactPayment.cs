using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Contacts.Domain;

/// <summary>
/// Which way the money moved. <c>Out</c> is us paying a supplier (settles A/P),
/// <c>In</c> is us collecting from a customer (settles A/R).
/// </summary>
public enum ContactPaymentDirection
{
    Out = 0,
    In = 1
}

public enum ContactPaymentMethod
{
    Cash = 0,
    Card = 1,
    BankTransfer = 2,
    Wallet = 3,
    Cheque = 4
}

/// <summary>
/// One payment against a contact's running balance, recorded from a single form rather
/// than bill by bill.
///
/// This is the header. For a supplier payment the money is split across that supplier's
/// open bills as <see cref="CloudRestaurent.Modules.Inventory.Domain.SupplierBillPayment"/>
/// rows that point back here, so a 25 paid against a 100 bill leaves the bill showing 75
/// outstanding without anyone opening the bill itself. A customer receipt has nothing to
/// allocate to yet (there are no credit sales), so it stays unallocated and simply reduces
/// what the customer owes.
/// </summary>
public class ContactPayment : AuditableEntity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid ContactId { get; private set; }
    public ContactPaymentDirection Direction { get; private set; }

    /// <summary>Human-facing reference, e.g. PAY-000042 / RCP-000042.</summary>
    public string Number { get; private set; } = null!;

    public Money Amount { get; private set; }

    /// <summary>
    /// How much of <see cref="Amount"/> was applied to specific documents. The remainder
    /// sits against the contact's opening balance / as an advance.
    /// </summary>
    public decimal AllocatedAmount { get; private set; }

    public ContactPaymentMethod Method { get; private set; }

    /// <summary>Cheque number, transfer reference, receipt book number…</summary>
    public string? Reference { get; private set; }

    /// <summary>
    /// The date the money actually changed hands — not the date it was keyed in. Cash
    /// gets entered late, and the ledger should reflect when it moved.
    /// </summary>
    public DateOnly PaidOn { get; private set; }

    public Guid? BranchId { get; private set; }
    public string? Notes { get; private set; }
    public Guid CreatedByUserId { get; private set; }

    private ContactPayment() { }

    public ContactPayment(
        Guid id, Guid tenantId, Guid contactId, ContactPaymentDirection direction,
        string number, Money amount, ContactPaymentMethod method, string? reference,
        DateOnly paidOn, Guid? branchId, string? notes, Guid createdByUserId)
    {
        if (amount.Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "Payment amount must be > 0.");

        Id = id;
        TenantId = tenantId;
        ContactId = contactId;
        Direction = direction;
        Number = number;
        Amount = amount;
        Method = method;
        Reference = reference;
        PaidOn = paidOn;
        BranchId = branchId;
        Notes = notes;
        CreatedByUserId = createdByUserId;
        AllocatedAmount = 0m;
    }

    public void RecordAllocation(decimal amount)
    {
        if (amount <= 0) return;
        if (AllocatedAmount + amount > Amount.Amount + 0.0001m)
            throw new InvalidOperationException(
                $"Allocating {amount} would exceed the payment total of {Amount.Amount}.");
        AllocatedAmount += amount;
    }

    /// <summary>Part of the payment not tied to a specific bill — an advance, or opening balance.</summary>
    public decimal Unallocated() => Math.Max(0, Amount.Amount - AllocatedAmount);
}
