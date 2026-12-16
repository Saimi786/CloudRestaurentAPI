using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Accounting.Domain;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Inventory.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using CloudRestaurent.Modules.Contacts.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Accounting.Infrastructure;

public sealed class LedgerPoster(IAppDbContext db) : ILedgerPoster
{
    public async Task PostOrderClosedAsync(Guid tenantId, Guid orderId, CancellationToken ct)
    {
        var batchId = $"SALE-{orderId:N}";

        // Idempotent: skip if already posted.
        if (await db.Set<AccountTransaction>().AnyAsync(t => t.BatchId == batchId, ct))
            return;

        var order = await db.Set<Order>().AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null || order.Status != OrderStatus.Closed) return;

        var payments = await db.Set<Payment>().AsNoTracking()
            .Where(p => p.OrderId == orderId)
            .ToListAsync(ct);

        // Resolve the canonical accounts. If anything's missing the tenant skipped
        // chart-of-accounts seeding — log silently for now and bail.
        var accounts = await db.Set<Account>().AsNoTracking()
            .Where(a => a.IsActive).ToListAsync(ct);
        var byCode = accounts.ToDictionary(a => a.Code);
        if (!byCode.ContainsKey("4000") || !byCode.ContainsKey("2200")) return;

        var revenueAcct = byCode["4000"];                      // Sales Revenue
        var taxPayableAcct = byCode["2200"];                   // Tax Payable
        var discountAcct = byCode.GetValueOrDefault("4500");   // Discounts Given (optional)
        var cashAcct = byCode.GetValueOrDefault("1000");
        var bankAcct = byCode.GetValueOrDefault("1010");
        var walletAcct = byCode.GetValueOrDefault("1020") ?? bankAcct ?? cashAcct;

        var lines = new List<AccountTransaction>();
        var operationDate = order.ClosedAt ?? DateTimeOffset.UtcNow;
        var ccy = order.Currency;

        // Cash handed over beyond the bill went back as change; only what was kept is income.
        var change = order.IsCreditSale ? 0m : Math.Max(0m, payments.Sum(p => p.Amount.Amount) - order.GrandTotalAmount);

        // Debits: cash/bank/wallet for each payment received
        foreach (var p in payments.OrderByDescending(p => p.Method == PaymentMethod.Cash))
        {
            var received = p.Amount.Amount;
            if (change > 0)
            {
                var back = Math.Min(change, received);
                received -= back;
                change -= back;
            }
            if (received <= 0) continue;
            var paymentAcct = p.Method switch
            {
                PaymentMethod.Cash => cashAcct,
                PaymentMethod.Card => bankAcct,
                PaymentMethod.BankTransfer => bankAcct,
                PaymentMethod.Wallet => walletAcct,
                _ => cashAcct
            };
            if (paymentAcct is null) continue;
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, paymentAcct.Id, LedgerSide.Debit,
                received, ccy, "Sale", orderId,
                $"Payment via {p.Method} for {order.OrderNumber}", batchId, operationDate));
        }

        // Debit: Accounts Receivable for whatever the customer still owes on a credit
        // sale. Without this the entry wouldn't balance — revenue was earned but no cash
        // came in.
        if (order.IsCreditSale)
        {
            var owing = order.GrandTotalAmount - payments.Sum(p => p.Amount.Amount);
            var arAcct = byCode.GetValueOrDefault("1100");
            if (owing > 0 && arAcct is not null)
            {
                lines.Add(new AccountTransaction(
                    Guid.NewGuid(), tenantId, arAcct.Id, LedgerSide.Debit,
                    owing, ccy, "Sale", orderId,
                    $"On account — {order.OrderNumber}", batchId, operationDate));
            }
        }

        // Debit: Discount (contra-revenue) if any
        // Everything taken off the bill: manual discount, promotions, redeemed points.
        // Worked back from the total, because a bill never goes below zero however big the
        // discounts on it are.
        var discounts = order.SubtotalAmount + order.TaxAmount - order.GrandTotalAmount;
        if (discounts > 0 && discountAcct is not null)
        {
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, discountAcct.Id, LedgerSide.Debit,
                discounts, ccy, "Sale", orderId,
                $"Discount on {order.OrderNumber}", batchId, operationDate));
        }

        // Credits: Sales Revenue (subtotal), Tax Payable (tax)
        // Without a discounts account the discount simply comes off revenue.
        var revenue = discountAcct is null ? order.SubtotalAmount - discounts : order.SubtotalAmount;
        if (revenue > 0)
        {
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, revenueAcct.Id, LedgerSide.Credit,
                revenue, ccy, "Sale", orderId,
                $"Sales for {order.OrderNumber}", batchId, operationDate));
        }
        if (order.TaxAmount > 0)
        {
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, taxPayableAcct.Id, LedgerSide.Credit,
                order.TaxAmount, ccy, "Sale", orderId,
                $"Tax collected on {order.OrderNumber}", batchId, operationDate));
        }

        if (lines.Count == 0) return;

        // What the goods cost us, as worked out when the stock left: expense up, inventory down.
        var cost = await db.Set<OrderLine>().AsNoTracking()
            .Where(l => l.OrderId == orderId).SumAsync(l => (decimal?)l.CostAmount, ct) ?? 0m;
        if (cost > 0 && byCode.TryGetValue("5000", out var cogsAcct) && byCode.TryGetValue("1200", out var inventoryAcct))
        {
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, cogsAcct.Id, LedgerSide.Debit,
                cost, ccy, "Sale", orderId,
                $"Cost of goods on {order.OrderNumber}", batchId, operationDate));
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, inventoryAcct.Id, LedgerSide.Credit,
                cost, ccy, "Sale", orderId,
                $"Stock used on {order.OrderNumber}", batchId, operationDate));
        }

        // Sanity: debits should equal credits (within rounding).
        var debits = lines.Where(l => l.Side == LedgerSide.Debit).Sum(l => l.Amount);
        var credits = lines.Where(l => l.Side == LedgerSide.Credit).Sum(l => l.Amount);
        if (Math.Abs(debits - credits) > 0.01m)
        {
            // Out of balance — would corrupt the ledger. Bail rather than commit half-baked entries.
            // (In v2 this becomes an explicit "post failed" event the operator can replay.)
            return;
        }

        foreach (var l in lines) db.Set<AccountTransaction>().Add(l);
        await db.SaveChangesAsync(ct);
    }

    public async Task PostRefundAsync(Guid tenantId, Guid refundId, CancellationToken ct)
    {
        var batchId = $"REFUND-{refundId:N}";
        if (await db.Set<AccountTransaction>().AnyAsync(t => t.BatchId == batchId, ct))
            return;

        var refund = await db.Set<Refund>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == refundId, ct);
        if (refund is null) return;

        var order = await db.Set<Order>().AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == refund.OrderId, ct);
        if (order is null) return;

        var accounts = await db.Set<Account>().AsNoTracking()
            .Where(a => a.IsActive).ToListAsync(ct);
        var byCode = accounts.ToDictionary(a => a.Code);
        if (!byCode.ContainsKey("4000") || !byCode.ContainsKey("2200")) return;

        var revenueAcct = byCode["4000"];
        var taxPayableAcct = byCode["2200"];
        var cashAcct = byCode.GetValueOrDefault("1000");
        var bankAcct = byCode.GetValueOrDefault("1010");
        var walletAcct = byCode.GetValueOrDefault("1020") ?? bankAcct ?? cashAcct;

        var refundAcct = refund.Method switch
        {
            PaymentMethod.Cash => cashAcct,
            PaymentMethod.Card => bankAcct,
            PaymentMethod.BankTransfer => bankAcct,
            PaymentMethod.Wallet => walletAcct,
            _ => cashAcct
        };
        if (refundAcct is null) return;

        // The share of the bill given back takes the same share of its tax, so refunding a
        // whole bill takes back all the tax on it, discount or no discount.
        var refundTax = order.GrandTotalAmount <= 0 ? 0m : Math.Min(refund.Amount,
            Math.Round(refund.Amount * order.TaxAmount / order.GrandTotalAmount, 4));
        var refundSubtotal = refund.Amount - refundTax;

        var lines = new List<AccountTransaction>();
        var op = refund.RefundedAt;
        var ccy = refund.Currency;

        // Credit Cash/Bank — money out
        if (refund.PaidOutAmount > 0)
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, refundAcct.Id, LedgerSide.Credit,
                refund.PaidOutAmount, ccy, "Refund", refundId,
                $"Refund on {order.OrderNumber}", batchId, op));
        // Credit Accounts Receivable — the customer simply owes less
        if (refund.AccountAmount > 0)
        {
            if (byCode.GetValueOrDefault("1100") is not { } arAcct) return;
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, arAcct.Id, LedgerSide.Credit,
                refund.AccountAmount, ccy, "Refund", refundId,
                $"Returned on account — {order.OrderNumber}", batchId, op));
        }

        // Debit Sales Revenue + Tax Payable — reverse what was booked
        if (refundSubtotal > 0)
        {
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, revenueAcct.Id, LedgerSide.Debit,
                refundSubtotal, ccy, "Refund", refundId,
                $"Sales reversal on {order.OrderNumber}", batchId, op));
        }
        if (refundTax > 0)
        {
            lines.Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, taxPayableAcct.Id, LedgerSide.Debit,
                refundTax, ccy, "Refund", refundId,
                $"Tax reversal on {order.OrderNumber}", batchId, op));
        }

        // Goods that went back on the shelf are stock again, not a cost. Food that was made
        // and returned stays a cost: the ingredients are gone either way.
        var restocked = await (
            from rl in db.Set<RefundLine>().AsNoTracking()
            join ol in db.Set<OrderLine>().AsNoTracking() on rl.OrderLineId equals ol.Id
            join p in db.Set<Product>().AsNoTracking() on ol.ProductId equals p.Id
            where rl.RefundId == refundId && rl.Restock
            select new
            {
                rl.Quantity, Sold = ol.Quantity, ol.CostAmount, p.IsSold, List = p.BasePrice.Amount,
                Cost = EF.Property<decimal?>(p, "CostPriceAmount")
            }).ToListAsync(ct);
        var costBack = Math.Round(restocked.Sum(r => r.CostAmount * r.Quantity / r.Sold), 4);
        // It goes back on the shelf at what that item is worth now, which a purchase since the
        // sale may have changed.
        var shelfValue = Math.Round(restocked.Sum(r => r.Quantity * StockCost.Of(r.Cost, r.List, r.IsSold)), 4);
        if (byCode.TryGetValue("5000", out var cogsAcct) && byCode.TryGetValue("1200", out var inventoryAcct)
            && byCode.TryGetValue("5200", out var lossAcct))
        {
            void Add(Account account, decimal debit, string text)
            {
                if (debit == 0) return;
                lines.Add(new AccountTransaction(
                    Guid.NewGuid(), tenantId, account.Id, debit > 0 ? LedgerSide.Debit : LedgerSide.Credit,
                    Math.Abs(debit), ccy, "Refund", refundId, text, batchId, op));
            }
            Add(inventoryAcct, shelfValue, $"Back in stock from {order.OrderNumber}");
            Add(cogsAcct, -costBack, $"Cost reversal on {order.OrderNumber}");
            Add(lossAcct, costBack - shelfValue, $"Cost changed since {order.OrderNumber}");
        }

        var debits = lines.Where(l => l.Side == LedgerSide.Debit).Sum(l => l.Amount);
        var credits = lines.Where(l => l.Side == LedgerSide.Credit).Sum(l => l.Amount);
        if (Math.Abs(debits - credits) > 0.01m) return;

        foreach (var l in lines) db.Set<AccountTransaction>().Add(l);
        await db.SaveChangesAsync(ct);
    }

    public async Task PostPurchaseReturnAsync(
        Guid tenantId, Guid purchaseReturnId, decimal value, decimal stockValue, string currency,
        DateTimeOffset operationDate, CancellationToken ct)
    {
        var batchId = $"PRET-{purchaseReturnId:N}";
        if (await db.Set<AccountTransaction>().AnyAsync(t => t.BatchId == batchId, ct)) return;
        if (value <= 0) return;

        var accounts = await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct);
        var byCode = accounts.ToDictionary(a => a.Code);
        var inventory = byCode.GetValueOrDefault("1200");
        var ap = byCode.GetValueOrDefault("2100");
        if (inventory is null || ap is null) return;

        db.Set<AccountTransaction>().Add(new AccountTransaction(
            Guid.NewGuid(), tenantId, ap.Id, LedgerSide.Debit,
            value, currency, "PurchaseReturn", purchaseReturnId,
            "AP reduced by goods returned", batchId, operationDate));
        if (stockValue > 0)
            db.Set<AccountTransaction>().Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, inventory.Id, LedgerSide.Credit,
                stockValue, currency, "PurchaseReturn", purchaseReturnId,
                "Inventory returned to supplier", batchId, operationDate));
        // The supplier's price for it and what we carried it at are rarely the same.
        var gain = value - stockValue;
        if (gain != 0 && byCode.GetValueOrDefault("5200") is { } loss)
            db.Set<AccountTransaction>().Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, loss.Id, gain > 0 ? LedgerSide.Credit : LedgerSide.Debit,
                Math.Abs(gain), currency, "PurchaseReturn", purchaseReturnId,
                "Returned at a different price than it was carried at", batchId, operationDate));
    }

    public async Task PostGoodsReceiptAsync(
        Guid tenantId, Guid purchaseOrderId, Guid grnBatchId, decimal value, string currency,
        DateTimeOffset operationDate, CancellationToken ct)
    {
        var batchId = $"GRN-{grnBatchId:N}";
        if (await db.Set<AccountTransaction>().AnyAsync(t => t.BatchId == batchId, ct)) return;
        if (value <= 0) return;

        var accounts = await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct);
        var byCode = accounts.ToDictionary(a => a.Code);
        var inventory = byCode.GetValueOrDefault("1200");
        var ap = byCode.GetValueOrDefault("2100");
        if (inventory is null || ap is null) return;

        db.Set<AccountTransaction>().Add(new AccountTransaction(
            Guid.NewGuid(), tenantId, inventory.Id, LedgerSide.Debit,
            value, currency, "GoodsReceipt", purchaseOrderId,
            $"GRN value for PO {purchaseOrderId:N}"[..30], batchId, operationDate));
        db.Set<AccountTransaction>().Add(new AccountTransaction(
            Guid.NewGuid(), tenantId, ap.Id, LedgerSide.Credit,
            value, currency, "GoodsReceipt", purchaseOrderId,
            "AP for goods received", batchId, operationDate));

        await db.SaveChangesAsync(ct);
    }

    public async Task PostSupplierBillPaymentAsync(Guid tenantId, Guid paymentId, CancellationToken ct)
    {
        var batchId = $"APPAY-{paymentId:N}";
        if (await db.Set<AccountTransaction>().AnyAsync(t => t.BatchId == batchId, ct)) return;

        var payment = await db.Set<SupplierBillPayment>().AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is null) return;

        var bill = await db.Set<SupplierBill>().AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == payment.BillId, ct);
        if (bill is null) return;

        var accounts = await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct);
        var byCode = accounts.ToDictionary(a => a.Code);
        var ap = byCode.GetValueOrDefault("2100");
        if (ap is null) return;

        var cashAcct = byCode.GetValueOrDefault("1000");
        var bankAcct = byCode.GetValueOrDefault("1010");
        var walletAcct = byCode.GetValueOrDefault("1020") ?? bankAcct ?? cashAcct;

        var paymentAcct = payment.Method switch
        {
            SupplierBillPaymentMethod.Cash => cashAcct,
            SupplierBillPaymentMethod.Card => bankAcct,
            SupplierBillPaymentMethod.BankTransfer => bankAcct,
            SupplierBillPaymentMethod.Wallet => walletAcct,
            _ => cashAcct
        };
        if (paymentAcct is null) return;

        db.Set<AccountTransaction>().Add(new AccountTransaction(
            Guid.NewGuid(), tenantId, ap.Id, LedgerSide.Debit,
            payment.Amount, bill.Currency, "BillPayment", payment.Id,
            $"Pay bill {bill.Number}", batchId, payment.PaidAt));
        db.Set<AccountTransaction>().Add(new AccountTransaction(
            Guid.NewGuid(), tenantId, paymentAcct.Id, LedgerSide.Credit,
            payment.Amount, bill.Currency, "BillPayment", payment.Id,
            $"Paid {payment.Method}", batchId, payment.PaidAt));

        await db.SaveChangesAsync(ct);
    }

    public async Task PostContactReceiptAsync(Guid tenantId, Guid contactPaymentId, CancellationToken ct)
    {
        var batchId = $"ARRCP-{contactPaymentId:N}";
        if (await db.Set<AccountTransaction>().AnyAsync(t => t.BatchId == batchId, ct)) return;

        var payment = await db.Set<ContactPayment>().AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == contactPaymentId, ct);
        if (payment is null || payment.Direction != ContactPaymentDirection.In) return;

        // The receipt may be settling an opening balance; that has to be on the books first.
        await PostCustomerOpeningBalancesAsync(tenantId, ct);

        var accounts = await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct);
        var byCode = accounts.ToDictionary(a => a.Code);
        var ar = byCode.GetValueOrDefault("1100");
        if (ar is null) return;

        var cashAcct = byCode.GetValueOrDefault("1000");
        var bankAcct = byCode.GetValueOrDefault("1010");
        var walletAcct = byCode.GetValueOrDefault("1020") ?? bankAcct ?? cashAcct;

        var receiptAcct = payment.Method switch
        {
            ContactPaymentMethod.Cash => cashAcct,
            ContactPaymentMethod.Card => bankAcct,
            ContactPaymentMethod.BankTransfer => bankAcct,
            ContactPaymentMethod.Cheque => bankAcct,
            ContactPaymentMethod.Wallet => walletAcct,
            _ => cashAcct
        };
        if (receiptAcct is null) return;

        var when = new DateTimeOffset(payment.PaidOn.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var amount = payment.Amount.Amount;
        var currency = payment.Amount.Currency;

        db.Set<AccountTransaction>().Add(new AccountTransaction(
            Guid.NewGuid(), tenantId, receiptAcct.Id, LedgerSide.Debit,
            amount, currency, "ContactReceipt", payment.Id,
            $"Receipt {payment.Number}", batchId, when));
        db.Set<AccountTransaction>().Add(new AccountTransaction(
            Guid.NewGuid(), tenantId, ar.Id, LedgerSide.Credit,
            amount, currency, "ContactReceipt", payment.Id,
            "Customer payment received", batchId, when));

        await db.SaveChangesAsync(ct);
    }

    public async Task PostCustomerOpeningBalancesAsync(Guid tenantId, CancellationToken ct)
    {
        const string source = "OpeningBalance";
        var pending = await db.Set<Customer>().AsNoTracking()
            .Where(c => (c.Type == ContactType.Customer || c.Type == ContactType.Both)
                     && c.OpeningBalance.Amount > 0
                     && !db.Set<AccountTransaction>().Any(t => t.SourceType == source && t.SourceId == c.Id))
            .ToListAsync(ct);
        if (pending.Count == 0) return;

        var byCode = await db.Set<Account>().AsNoTracking()
            .Where(a => a.IsActive && (a.Code == "1100" || a.Code == "3000"))
            .ToDictionaryAsync(a => a.Code, ct);
        if (!byCode.TryGetValue("1100", out var ar) || !byCode.TryGetValue("3000", out var equity)) return;

        foreach (var c in pending)
        {
            var batchId = $"OPEN-{c.Id:N}";
            foreach (var (account, side) in new[] { (ar, LedgerSide.Debit), (equity, LedgerSide.Credit) })
                db.Set<AccountTransaction>().Add(new AccountTransaction(
                    Guid.NewGuid(), tenantId, account.Id, side,
                    c.OpeningBalance.Amount, c.OpeningBalance.Currency, source, c.Id,
                    "Customer opening balance", batchId, c.CreatedAt));
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task PostSupplierOpeningBalancesAsync(Guid tenantId, CancellationToken ct)
    {
        const string openingSource = "OpeningBalance", paymentSource = "SupplierPayment";
        var byCode = (await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct))
            .ToDictionary(a => a.Code);
        if (!byCode.TryGetValue("2100", out var ap) || !byCode.TryGetValue("3000", out var equity)) return;

        var openings = await db.Set<Customer>().AsNoTracking()
            .Where(c => c.Type == ContactType.Supplier && c.OpeningBalance.Amount > 0
                     && !db.Set<AccountTransaction>().Any(t => t.SourceType == openingSource && t.SourceId == c.Id))
            .ToListAsync(ct);
        foreach (var c in openings)
            foreach (var (account, side) in new[] { (equity, LedgerSide.Debit), (ap, LedgerSide.Credit) })
                db.Set<AccountTransaction>().Add(new AccountTransaction(
                    Guid.NewGuid(), tenantId, account.Id, side,
                    c.OpeningBalance.Amount, c.OpeningBalance.Currency, openingSource, c.Id,
                    "Supplier opening balance", $"OPEN-{c.Id:N}", c.CreatedAt));

        // The part spread over bills is posted per bill; this is what was left over.
        var payments = await db.Set<ContactPayment>().AsNoTracking()
            .Where(p => p.Direction == ContactPaymentDirection.Out && p.Amount.Amount > p.AllocatedAmount
                     && !db.Set<AccountTransaction>().Any(t => t.SourceType == paymentSource && t.SourceId == p.Id))
            .ToListAsync(ct);
        foreach (var p in payments)
        {
            var paidFrom = p.Method switch
            {
                ContactPaymentMethod.Cash => byCode.GetValueOrDefault("1000"),
                ContactPaymentMethod.Wallet => byCode.GetValueOrDefault("1020") ?? byCode.GetValueOrDefault("1010"),
                _ => byCode.GetValueOrDefault("1010")
            };
            if (paidFrom is null) continue;
            var when = new DateTimeOffset(p.PaidOn.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            foreach (var (account, side) in new[] { (ap, LedgerSide.Debit), (paidFrom, LedgerSide.Credit) })
                db.Set<AccountTransaction>().Add(new AccountTransaction(
                    Guid.NewGuid(), tenantId, account.Id, side,
                    p.Amount.Amount - p.AllocatedAmount, p.Amount.Currency, paymentSource, p.Id,
                    $"Paid to supplier {p.Number}", $"SPAY-{p.Id:N}", when));
        }
        if (openings.Count + payments.Count > 0) await db.SaveChangesAsync(ct);
    }

    public async Task PostStockAdjustmentAsync(Guid tenantId, Guid stockMovementId, CancellationToken ct)
    {
        var batchId = $"STOCK-{stockMovementId:N}";
        if (await db.Set<AccountTransaction>().AnyAsync(t => t.BatchId == batchId, ct)) return;

        var m = await db.Set<StockMovement>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == stockMovementId, ct);
        if (m is null || m.Type is not (StockMovementType.Adjustment or StockMovementType.Wastage or StockMovementType.Purchase))
            return;

        var price = await db.Set<Product>().AsNoTracking().Where(p => p.Id == m.ProductId)
            .Select(p => new { Cost = EF.Property<decimal?>(p, "CostPriceAmount"), p.BasePrice, p.IsSold })
            .FirstOrDefaultAsync(ct);
        if (price is null) return;
        var value = Math.Round(Math.Abs(m.QuantityInProductUnit) * StockCost.Of(price.Cost, price.BasePrice.Amount, price.IsSold), 4);
        if (value <= 0) return;

        var byCode = (await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct))
            .ToDictionary(a => a.Code);
        if (!byCode.TryGetValue("1200", out var inventory)) return;

        var stockIn = m.QuantityInProductUnit > 0;
        // Stock brought in from outside the system (the first count, or goods recorded with
        // no supplier) is capital, not a gain. Later counts up undo earlier counts down.
        var broughtIn = stockIn && (m.Type == StockMovementType.Purchase
            || !await db.Set<StockMovement>().AnyAsync(x =>
                x.Id != m.Id && x.BranchId == m.BranchId && x.ProductId == m.ProductId, ct));
        if (!byCode.TryGetValue(broughtIn ? "3000" : "5200", out var other)) return;

        foreach (var (account, side) in new[]
                 {
                     (inventory, stockIn ? LedgerSide.Debit : LedgerSide.Credit),
                     (other, stockIn ? LedgerSide.Credit : LedgerSide.Debit)
                 })
            db.Set<AccountTransaction>().Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, account.Id, side, value, price.BasePrice.Currency,
                "StockAdjustment", m.Id, $"Stock {m.Type}", batchId, m.OccurredAt));
        await db.SaveChangesAsync(ct);
    }

    public async Task PostSupplierBillDifferenceAsync(
        Guid tenantId, Guid billId, decimal difference, string currency, CancellationToken ct)
    {
        if (difference == 0) return;
        var byCode = (await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct))
            .ToDictionary(a => a.Code);
        // The goods stay on the shelf at the price they were received at; being charged more or
        // less than that is a cost or a saving.
        if (!byCode.TryGetValue("5200", out var variance) || !byCode.TryGetValue("2100", out var ap)) return;

        var batchId = $"BILLADJ-{Guid.NewGuid():N}";
        foreach (var (account, side) in new[]
                 {
                     (variance, difference > 0 ? LedgerSide.Debit : LedgerSide.Credit),
                     (ap, difference > 0 ? LedgerSide.Credit : LedgerSide.Debit)
                 })
            db.Set<AccountTransaction>().Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, account.Id, side, Math.Abs(difference), currency,
                "BillDifference", billId, "Supplier invoice differs from goods received", batchId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(ct);
    }

    public async Task PostStockValueChangeAsync(
        Guid tenantId, Guid sourceId, decimal value, bool broughtIn, string description, CancellationToken ct)
    {
        if (Math.Abs(value) < 0.01m) return;
        var byCode = (await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct))
            .ToDictionary(a => a.Code);
        if (!byCode.TryGetValue("1200", out var inventory)
            || !byCode.TryGetValue(broughtIn ? "3000" : "5200", out var other)) return;
        var currency = await db.Set<CloudRestaurent.Domain.Tenants.BusinessSettings>().AsNoTracking()
            .Select(b => b.DefaultCurrency).FirstOrDefaultAsync(ct) ?? "PKR";

        var batchId = $"REVAL-{Guid.NewGuid():N}";
        foreach (var (account, side) in new[]
                 {
                     (inventory, value > 0 ? LedgerSide.Debit : LedgerSide.Credit),
                     (other, value > 0 ? LedgerSide.Credit : LedgerSide.Debit)
                 })
            db.Set<AccountTransaction>().Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, account.Id, side, Math.Round(Math.Abs(value), 4), currency,
                "StockRevaluation", sourceId, description, batchId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(ct);
    }

    public async Task PostCostChangeAsync(
        Guid tenantId, Guid productId, decimal oldUnitCost, decimal newUnitCost, CancellationToken ct)
    {
        if (oldUnitCost == newUnitCost) return;
        var held = await db.Set<StockBalance>().AsNoTracking()
            .Where(b => b.ProductId == productId).SumAsync(b => (decimal?)b.Quantity, ct) ?? 0m;
        // Putting in a cost that was missing values stock the owner already had.
        await PostStockValueChangeAsync(
            tenantId, productId, held * (newUnitCost - oldUnitCost), oldUnitCost == 0, "Cost price changed", ct);
    }

    public async Task PostOpeningBalanceChangeAsync(
        Guid tenantId, Guid contactId, bool isSupplier, decimal difference, string currency, CancellationToken ct)
    {
        if (difference == 0) return;
        // Never posted yet: the new figure goes in as the opening balance itself.
        if (!await db.Set<AccountTransaction>().AnyAsync(t => t.SourceType == "OpeningBalance" && t.SourceId == contactId, ct))
        {
            await PostCustomerOpeningBalancesAsync(tenantId, ct);
            await PostSupplierOpeningBalancesAsync(tenantId, ct);
            return;
        }
        var byCode = (await db.Set<Account>().AsNoTracking().Where(a => a.IsActive).ToListAsync(ct))
            .ToDictionary(a => a.Code);
        if (!byCode.TryGetValue(isSupplier ? "2100" : "1100", out var account)
            || !byCode.TryGetValue("3000", out var equity)) return;

        // A customer owing more is a debit; owing a supplier more is a credit.
        var accountSide = difference > 0 != isSupplier ? LedgerSide.Debit : LedgerSide.Credit;
        var equitySide = accountSide == LedgerSide.Debit ? LedgerSide.Credit : LedgerSide.Debit;
        var batchId = $"OPENADJ-{Guid.NewGuid():N}";
        foreach (var (a, side) in new[] { (account, accountSide), (equity, equitySide) })
            db.Set<AccountTransaction>().Add(new AccountTransaction(
                Guid.NewGuid(), tenantId, a.Id, side, Math.Abs(difference), currency,
                "OpeningBalanceChange", contactId, "Opening balance corrected", batchId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(ct);
    }

    public async Task PostExpenseAsync(Guid tenantId, Guid expenseId, CancellationToken ct)
    {
        var batchId = $"EXPENSE-{expenseId:N}";
        if (await db.Set<AccountTransaction>().AnyAsync(t => t.BatchId == batchId, ct))
            return;

        var expense = await db.Set<Expense>().AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == expenseId, ct);
        if (expense is null) return;

        var accounts = await db.Set<Account>().AsNoTracking()
            .Where(a => a.IsActive).ToListAsync(ct);
        var byCode = accounts.ToDictionary(a => a.Code);
        var cashAcct = byCode.GetValueOrDefault("1000");
        var bankAcct = byCode.GetValueOrDefault("1010");
        var walletAcct = byCode.GetValueOrDefault("1020") ?? bankAcct ?? cashAcct;

        var paymentAcct = expense.Method switch
        {
            PaymentMethod.Cash => cashAcct,
            PaymentMethod.Card => bankAcct,
            PaymentMethod.BankTransfer => bankAcct,
            PaymentMethod.Wallet => walletAcct,
            _ => cashAcct
        };
        if (paymentAcct is null) return;

        var expenseAcct = await db.Set<Account>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == expense.ExpenseAccountId, ct);
        if (expenseAcct is null) return;

        var lines = new List<AccountTransaction>
        {
            new(Guid.NewGuid(), tenantId, expenseAcct.Id, LedgerSide.Debit,
                expense.Amount, expense.Currency, "Expense", expenseId,
                expense.Description ?? "Expense", batchId, expense.OccurredAt),
            new(Guid.NewGuid(), tenantId, paymentAcct.Id, LedgerSide.Credit,
                expense.Amount, expense.Currency, "Expense", expenseId,
                $"Paid {expense.Method}", batchId, expense.OccurredAt)
        };

        foreach (var l in lines) db.Set<AccountTransaction>().Add(l);
        await db.SaveChangesAsync(ct);
    }
}
