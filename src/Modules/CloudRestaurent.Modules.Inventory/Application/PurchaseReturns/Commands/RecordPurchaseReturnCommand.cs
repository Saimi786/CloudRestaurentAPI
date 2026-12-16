using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Application.PurchaseReturns.Dtos;
using CloudRestaurent.Modules.Inventory.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Inventory.Application.PurchaseReturns.Commands;

public sealed record PurchaseReturnLineInput(
    Guid ProductId,
    Guid UnitId,
    decimal Quantity,
    decimal UnitCost);

public sealed record RecordPurchaseReturnCommand(
    Guid BranchId,
    Guid SupplierId,
    Guid? PurchaseOrderId,
    DateOnly? ReturnedOn,
    string? Reference,
    string? Reason,
    IReadOnlyList<PurchaseReturnLineInput> Lines) : IRequest<PurchaseReturnDto>, IExclusiveCommand;

public sealed class RecordPurchaseReturnValidator : AbstractValidator<RecordPurchaseReturnCommand>
{
    public RecordPurchaseReturnValidator()
    {
        RuleFor(x => x.BranchId).NotEmpty();
        RuleFor(x => x.SupplierId).NotEmpty().WithMessage("Choose the supplier the goods went back to.");
        RuleFor(x => x.Reference).MaximumLength(100);
        RuleFor(x => x.Reason).MaximumLength(1000);
        RuleFor(x => x.Lines).NotNull().NotEmpty().WithMessage("Add at least one line to return.");
        RuleForEach(x => x.Lines).ChildRules(l =>
        {
            l.RuleFor(x => x.ProductId).NotEmpty();
            l.RuleFor(x => x.UnitId).NotEmpty();
            l.RuleFor(x => x.Quantity).GreaterThan(0).WithMessage("Return quantity must be greater than zero.");
            l.RuleFor(x => x.UnitCost).GreaterThanOrEqualTo(0);
        });
    }
}

/// <summary>
/// Sends goods back to a supplier. This is the mirror image of receiving them:
/// stock leaves the branch, and the value comes off what we owe.
///
/// The money side is settled as a credit note against the supplier's open bills, oldest
/// first, rather than as a payment — nothing left the till, so recording it as cash would
/// overstate money paid out and understate the bank. Value beyond what the open bills can
/// absorb stays on the return as unallocated credit instead of being quietly dropped.
/// </summary>
public sealed class RecordPurchaseReturnHandler(
    IAppDbContext db,
    ITenantContext tenantContext,
    ICurrentUser currentUser,
    ILedgerPoster ledger)
    : IRequestHandler<RecordPurchaseReturnCommand, PurchaseReturnDto>
{
    public async Task<PurchaseReturnDto> Handle(RecordPurchaseReturnCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        // Returning stock out of an outlet you don't work at is as wrong as adding it.
        currentUser.EnsureCanAccess(request.BranchId);

        var branch = await db.Set<Branch>().FirstOrDefaultAsync(b => b.Id == request.BranchId, ct)
            ?? throw new NotFoundException("Branch", request.BranchId);

        var supplier = await db.Set<Customer>().FirstOrDefaultAsync(c => c.Id == request.SupplierId, ct)
            ?? throw new NotFoundException("Supplier", request.SupplierId);

        if (supplier.Type is not (ContactType.Supplier or ContactType.Both))
            throw new BusinessRuleException($"'{supplier.FullName}' is not a supplier.");

        string? poCurrency = null;

        if (request.PurchaseOrderId is { } poId)
        {
            var po = await db.Set<PurchaseOrder>().AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == poId, ct)
                ?? throw new NotFoundException("PurchaseOrder", poId);

            if (po.SupplierId != request.SupplierId)
                throw new BusinessRuleException("That purchase order belongs to a different supplier.");
            if (po.BranchId != request.BranchId)
                throw new BusinessRuleException("That purchase order belongs to a different branch.");

            poCurrency = po.Currency;
        }

        var productIds = request.Lines.Select(l => l.ProductId).Distinct().ToList();
        var products = await db.Set<Product>()
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        var missing = productIds.Where(id => !products.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new NotFoundException("Product", missing[0]);

        var unitIds = request.Lines.Select(l => l.UnitId)
            .Concat(products.Values.Select(p => p.UnitId))
            .Distinct().ToList();
        var units = await db.Set<Unit>().AsNoTracking()
            .Where(u => unitIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, ct);

        // Currency follows the purchase it reverses; otherwise the tenant's default.
        var currency = poCurrency
            ?? await db.Set<BusinessSettings>().AsNoTracking()
                .Select(b => b.DefaultCurrency).FirstOrDefaultAsync(ct)
            ?? "PKR";
        var returnedOn = request.ReturnedOn ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var occurredAt = DateTimeOffset.UtcNow;

        var seq = await db.Set<PurchaseReturn>().CountAsync(ct) + 1;
        var ret = new PurchaseReturn(
            Guid.NewGuid(), tenantId, request.BranchId, request.SupplierId, request.PurchaseOrderId,
            $"PRET-{seq:D5}", currency, returnedOn,
            string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim(),
            string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim());

        var balances = new Dictionary<Guid, StockBalance>();
        var stockValue = 0m;

        // Against an order, only what came in on it and hasn't gone back yet can be returned.
        var returnable = new Dictionary<Guid, decimal>();
        if (request.PurchaseOrderId is { } orderId)
        {
            var received = await (
                from l in db.Set<PurchaseOrderLine>().AsNoTracking()
                join u in db.Set<Unit>().AsNoTracking() on l.UnitId equals u.Id
                where l.PurchaseOrderId == orderId
                select new { l.ProductId, Base = l.ReceivedQuantity * u.ConversionFactor }).ToListAsync(ct);
            var sentBack = await (
                from l in db.Set<PurchaseReturnLine>().AsNoTracking()
                join r in db.Set<PurchaseReturn>().AsNoTracking() on l.PurchaseReturnId equals r.Id
                where r.PurchaseOrderId == orderId
                select new { l.ProductId, l.QuantityInProductUnit }).ToListAsync(ct);
            foreach (var p in products.Values.Where(p => units.ContainsKey(p.UnitId)))
                returnable[p.Id] = received.Where(x => x.ProductId == p.Id).Sum(x => x.Base) / units[p.UnitId].ConversionFactor
                    - sentBack.Where(x => x.ProductId == p.Id).Sum(x => x.QuantityInProductUnit);
        }

        foreach (var input in request.Lines)
        {
            var product = products[input.ProductId];

            if (!product.IsStockTracked)
                throw new BusinessRuleException(
                    $"Product '{product.Name}' is not stock-tracked, so there is no stock to send back.");

            if (!units.TryGetValue(input.UnitId, out var lineUnit))
                throw new NotFoundException("Unit", input.UnitId);
            if (!units.TryGetValue(product.UnitId, out var productUnit))
                throw new NotFoundException("Unit", product.UnitId);

            if (lineUnit.GroupId != productUnit.GroupId)
                throw new BusinessRuleException(
                    $"Unit '{lineUnit.Code}' is not in the same group as '{product.Name}' unit '{productUnit.Code}'. Cannot convert.");

            var qtyInProductUnit = input.Quantity * lineUnit.ConversionFactor / productUnit.ConversionFactor;

            if (request.PurchaseOrderId is not null)
            {
                var left = returnable[product.Id];
                if (qtyInProductUnit > left + 0.0001m)
                    throw new BusinessRuleException(
                        $"{product.Name}: only {Math.Max(0, left):0.###} {productUnit.Code} from that order can still be returned.");
                returnable[product.Id] = left - qtyInProductUnit;
            }
            stockValue += qtyInProductUnit * CloudRestaurent.Modules.Catalog.Domain.StockCost.Of(
                (decimal?)db.Entry(product).Property("CostPriceAmount").CurrentValue, product.BasePrice.Amount, product.IsSold);

            ret.AddLine(new PurchaseReturnLine(
                Guid.NewGuid(), ret.Id, product.Id, input.UnitId,
                input.Quantity, qtyInProductUnit, input.UnitCost));

            // A row created here is invisible to the next query until SaveChanges, so two
            // lines returning the same product would otherwise insert two balance rows.
            if (!balances.TryGetValue(product.Id, out var balance))
            {
                balance = await db.Set<StockBalance>()
                    .FirstOrDefaultAsync(b => b.BranchId == request.BranchId && b.ProductId == product.Id, ct);
                if (balance is null)
                {
                    balance = new StockBalance(Guid.NewGuid(), tenantId, request.BranchId, product.Id);
                    db.Set<StockBalance>().Add(balance);
                }
                balances[product.Id] = balance;
            }
            balance.Apply(-qtyInProductUnit, occurredAt);

            db.Set<StockMovement>().Add(new StockMovement(
                Guid.NewGuid(), tenantId, request.BranchId, product.Id, input.UnitId,
                StockMovementType.PurchaseReturn, -input.Quantity, -qtyInProductUnit,
                reference: ret.Number,
                notes: ret.Reason,
                occurredAt: occurredAt,
                contactId: request.SupplierId));
        }

        db.Set<PurchaseReturn>().Add(ret);

        // Settle against open bills, oldest first — the same order a payment would take.
        var openBills = await db.Set<SupplierBill>()
            .Where(b => b.SupplierId == request.SupplierId
                     && (b.Status == SupplierBillStatus.Open || b.Status == SupplierBillStatus.PartiallyPaid))
            .OrderBy(b => b.BillDate).ThenBy(b => b.Number)
            .ToListAsync(ct);

        var remaining = ret.TotalAmount;
        foreach (var bill in openBills)
        {
            if (remaining <= 0) break;
            var take = Math.Min(remaining, bill.Outstanding());
            if (take <= 0) continue;

            var settlement = new SupplierBillPayment(
                Guid.NewGuid(), bill.Id, take, SupplierBillPaymentMethod.CreditNote,
                reference: ret.Number, paidByUserId: currentUser.UserId ?? Guid.Empty,
                paidAt: occurredAt);

            // Both halves are needed: AddPayment keeps the bill's own totals right, and the
            // explicit Add registers the row as an insert. Relying on the navigation alone
            // leaves it tracked as a modification of a row that was never written.
            bill.AddPayment(settlement);
            db.Set<SupplierBillPayment>().Add(settlement);

            remaining -= take;
        }
        ret.RecordAllocation(ret.TotalAmount - remaining);

        await db.SaveChangesAsync(ct);

        // Exact reverse of the goods-receipt entry: the payable falls, inventory falls.
        await ledger.PostPurchaseReturnAsync(
            tenantId, ret.Id, ret.TotalAmount, Math.Round(stockValue, 4), currency, occurredAt, ct);
        await db.SaveChangesAsync(ct);

        return PurchaseReturnDto.From(ret, supplier, branch.Name, products, units);
    }
}
