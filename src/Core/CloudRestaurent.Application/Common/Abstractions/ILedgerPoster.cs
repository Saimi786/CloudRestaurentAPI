namespace CloudRestaurent.Application.Common.Abstractions;

/// <summary>
/// Contract for posting balanced debit/credit entries to the ledger.
/// Implementation lives in Modules.Accounting.Infrastructure; Sales handlers call
/// it when an order closes so the chart-of-accounts stays in sync without taking
/// a hard dependency on the Accounting module.
/// </summary>
public interface ILedgerPoster
{
    /// <summary>
    /// Post a closed order to the ledger:
    /// debit Cash/Bank (per payment method), credit Sales Revenue + Tax Payable, debit Discount.
    /// Idempotent — calling twice for the same orderId is a no-op.
    /// </summary>
    Task PostOrderClosedAsync(Guid tenantId, Guid orderId, CancellationToken ct);

    /// <summary>
    /// Reverse-post a refund: credit Cash/Bank (per refund method), debit Sales Revenue + Tax Payable proportionally.
    /// Idempotent per refundId.
    /// </summary>
    Task PostRefundAsync(Guid tenantId, Guid refundId, CancellationToken ct);

    /// <summary>
    /// Post an expense: debit the chosen Expense account, credit Cash/Bank by payment method.
    /// Idempotent per expenseId.
    /// </summary>
    Task PostExpenseAsync(Guid tenantId, Guid expenseId, CancellationToken ct);

    /// <summary>
    /// Post a goods-receipt: debit Inventory account by received-line value, credit AP.
    /// Idempotent per (purchaseOrderId, batchKey) — caller passes the GRN batch id so partial receives don't double-post.
    /// </summary>
    Task PostGoodsReceiptAsync(Guid tenantId, Guid purchaseOrderId, Guid grnBatchId, decimal value, string currency, DateTimeOffset operationDate, CancellationToken ct);

    /// <summary>
    /// Post a supplier bill payment: debit AP, credit Cash/Bank by method. Idempotent per paymentId.
    /// </summary>
    Task PostSupplierBillPaymentAsync(Guid tenantId, Guid paymentId, CancellationToken ct);

    /// <summary>
    /// Goods sent back to a supplier: the exact reverse of a goods receipt — the payable
    /// falls and inventory falls with it. No cash account is touched, because a return
    /// settles as credit rather than as money leaving the drawer.
    /// </summary>
    Task PostPurchaseReturnAsync(
        Guid tenantId, Guid purchaseReturnId, decimal value, decimal stockValue, string currency,
        DateTimeOffset operationDate, CancellationToken ct);

    /// <summary>
    /// Post money collected from a customer: debit Cash/Bank by method, credit Accounts
    /// Receivable. Idempotent per contactPaymentId.
    /// </summary>
    Task PostContactReceiptAsync(Guid tenantId, Guid contactPaymentId, CancellationToken ct);

    /// <summary>
    /// What customers already owed when they were entered: debit Accounts Receivable, credit
    /// Owner's Equity. Covers every customer not posted yet, so ones entered before this
    /// existed are picked up too. Idempotent per customer.
    /// </summary>
    Task PostCustomerOpeningBalancesAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// The supplier side of the same thing: what we already owed each supplier, and any part
    /// of a supplier payment that settled that rather than a bill. Covers everything not
    /// posted yet; idempotent.
    /// </summary>
    Task PostSupplierOpeningBalancesAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Stock written off, counted up or counted down by hand, valued at the product's cost.
    /// Losses are an expense; stock put in for the first time is the owner's.
    /// </summary>
    Task PostStockAdjustmentAsync(Guid tenantId, Guid stockMovementId, CancellationToken ct);

    /// <summary>
    /// Stock already on the shelf is now worth <paramref name="value"/> more (or less).
    /// <paramref name="broughtIn"/> when it had no value before, which makes it the owner's
    /// rather than a gain. Differences under a paisa are ignored.
    /// </summary>
    Task PostStockValueChangeAsync(
        Guid tenantId, Guid sourceId, decimal value, bool broughtIn, string description, CancellationToken ct);

    /// <summary>A product's cost price was changed by hand: revalue what is held of it.</summary>
    Task PostCostChangeAsync(
        Guid tenantId, Guid productId, decimal oldUnitCost, decimal newUnitCost, CancellationToken ct);

    /// <summary>A wrongly entered opening balance was corrected by <paramref name="difference"/>.</summary>
    Task PostOpeningBalanceChangeAsync(
        Guid tenantId, Guid contactId, bool isSupplier, decimal difference, string currency, CancellationToken ct);

    /// <summary>
    /// The supplier's invoice differs from what the goods were received at, by
    /// <paramref name="difference"/> (positive: they charged more).
    /// </summary>
    Task PostSupplierBillDifferenceAsync(
        Guid tenantId, Guid billId, decimal difference, string currency, CancellationToken ct);
}
