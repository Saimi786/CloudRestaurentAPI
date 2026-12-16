using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Inventory.Application.Payments;

/// <summary>
/// What sits on a supplier's account besides their open bills: the balance carried over at
/// set-up, and money or goods they hold of ours that no bill has absorbed yet.
/// </summary>
internal sealed record SupplierStanding(decimal OpeningRemaining, decimal Credit);

internal static class SupplierAccount
{
    /// <summary>
    /// Payments and returns not set against a bill pay off the opening balance first; what
    /// is left after that is credit towards the next bill. A contact who is also a customer
    /// has their opening balance counted on the customer side, not here.
    /// </summary>
    public static SupplierStanding Standing(ContactType type, decimal openingBalance, decimal unallocated)
    {
        var opening = type == ContactType.Supplier ? openingBalance : 0m;
        return new SupplierStanding(Math.Max(0, opening - unallocated), Math.Max(0, unallocated - opening));
    }

    /// <summary>Per supplier: paid to them or sent back to them, and not yet set against a bill.</summary>
    public static async Task<Dictionary<Guid, decimal>> UnallocatedAsync(
        IAppDbContext db, IReadOnlyCollection<Guid> supplierIds, CancellationToken ct)
    {
        var payments = await db.Set<ContactPayment>().AsNoTracking()
            .Where(p => supplierIds.Contains(p.ContactId) && p.Direction == ContactPaymentDirection.Out)
            .Select(p => new { Id = p.ContactId, Amount = p.Amount.Amount, p.AllocatedAmount }).ToListAsync(ct);
        var returns = await db.Set<PurchaseReturn>().AsNoTracking()
            .Where(r => supplierIds.Contains(r.SupplierId))
            .Select(r => new { Id = r.SupplierId, Amount = r.TotalAmount, r.AllocatedAmount }).ToListAsync(ct);
        return payments.Concat(returns).GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.Sum(x => Math.Max(0, x.Amount - x.AllocatedAmount)));
    }

    /// <summary>
    /// Set any credit we hold with the supplier against their open bills, oldest first.
    /// Moves no money and posts nothing: the ledger took the payment or return when it
    /// happened. Saves.
    /// </summary>
    public static async Task ApplyCreditAsync(
        IAppDbContext db, ILedgerPoster ledger, Guid tenantId, Guid supplierId, Guid userId, CancellationToken ct)
    {
        var supplier = await db.Set<Customer>().AsNoTracking().FirstAsync(c => c.Id == supplierId, ct);
        var unallocated = (await UnallocatedAsync(db, [supplierId], ct)).GetValueOrDefault(supplierId);
        var credit = Standing(supplier.Type, supplier.OpeningBalance.Amount, unallocated).Credit;
        if (credit <= 0.0001m) return;

        // Before any of it is marked as allocated, or it would never be posted.
        await ledger.PostSupplierOpeningBalancesAsync(tenantId, ct);

        var bills = await db.Set<SupplierBill>()
            .Where(b => b.SupplierId == supplierId
                     && (b.Status == SupplierBillStatus.Open || b.Status == SupplierBillStatus.PartiallyPaid))
            .OrderBy(b => b.BillDate).ThenBy(b => b.CreatedAt).ToListAsync(ct);
        if (bills.Count == 0) return;

        var returns = await db.Set<PurchaseReturn>()
            .Where(r => r.SupplierId == supplierId && r.TotalAmount > r.AllocatedAmount)
            .OrderBy(r => r.CreatedAt).ToListAsync(ct);
        var payments = await db.Set<ContactPayment>()
            .Where(p => p.ContactId == supplierId && p.Direction == ContactPaymentDirection.Out
                     && p.Amount.Amount > p.AllocatedAmount)
            .OrderBy(p => p.CreatedAt).ToListAsync(ct);

        var sources = returns
            .Select(r => (Left: r.UnallocatedAmount(), r.Number, PaymentId: (Guid?)null,
                Method: SupplierBillPaymentMethod.CreditNote,
                Use: (Action<decimal>)(a => r.RecordAllocation(r.AllocatedAmount + a))))
            .Concat(payments.Select(p => (Left: p.Unallocated(), p.Number, PaymentId: (Guid?)p.Id,
                Method: RecordSupplierPaymentHandler.MapMethod(p.Method),
                Use: (Action<decimal>)p.RecordAllocation)))
            .ToList();

        foreach (var (available, number, paymentId, method, use) in sources)
        {
            var left = Math.Min(available, credit);
            foreach (var bill in bills)
            {
                var take = Math.Min(left, bill.Outstanding());
                if (take <= 0.0001m) continue;
                var settlement = new SupplierBillPayment(
                    Guid.NewGuid(), bill.Id, take, method, number, userId, DateTimeOffset.UtcNow, paymentId);
                bill.AddPayment(settlement);
                db.Set<SupplierBillPayment>().Add(settlement);
                use(take);
                left -= take;
                credit -= take;
            }
        }
        await db.SaveChangesAsync(ct);
    }
}
