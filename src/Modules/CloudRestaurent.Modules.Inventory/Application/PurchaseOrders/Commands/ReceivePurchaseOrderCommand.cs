using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Inventory.Application.Payments;
using CloudRestaurent.Modules.Inventory.Application.PurchaseOrders.Dtos;
using CloudRestaurent.Modules.Inventory.Application.PurchaseOrders.Queries;
using CloudRestaurent.Modules.Inventory.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Inventory.Application.PurchaseOrders.Commands;

/// <summary>
/// GRN — receive (some or all of) a PO. Each line tells us how much of the ordered qty
/// just walked in. Creates StockMovement(Purchase) per line, advances the PO state, posts
/// GL inventory/AP entries, raises a SupplierBill for what arrived, and moves each
/// product's cost to the average of what is on the shelf and what just came in.
/// </summary>
public sealed record ReceivePurchaseOrderCommand(
    Guid PurchaseOrderId,
    string? SupplierBillReference,   // their invoice #, if available now
    DateOnly? BillDate,
    DateOnly? DueDate,
    IReadOnlyList<ReceiveLineInput> Lines)
    : IRequest<PurchaseOrderDto>, IExclusiveCommand;

public sealed class ReceivePurchaseOrderValidator : AbstractValidator<ReceivePurchaseOrderCommand>
{
    public ReceivePurchaseOrderValidator()
    {
        RuleFor(x => x.PurchaseOrderId).NotEmpty();
        RuleFor(x => x.SupplierBillReference).MaximumLength(60);
        RuleFor(x => x.Lines).NotEmpty();
        RuleForEach(x => x.Lines).ChildRules(l =>
        {
            l.RuleFor(x => x.LineId).NotEmpty();
            l.RuleFor(x => x.Quantity).GreaterThan(0);
        });
    }
}

public sealed class ReceivePurchaseOrderHandler(
    IAppDbContext db, ITenantContext tenant, ILedgerPoster ledger, IMediator mediator, ICurrentUser currentUser)
    : IRequestHandler<ReceivePurchaseOrderCommand, PurchaseOrderDto>
{
    public async Task<PurchaseOrderDto> Handle(ReceivePurchaseOrderCommand request, CancellationToken ct)
    {
        var tenantId = tenant.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        var po = await db.Set<PurchaseOrder>().Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Id == request.PurchaseOrderId, ct)
            ?? throw new NotFoundException("PurchaseOrder", request.PurchaseOrderId);

        // Receiving moves stock; it belongs to whoever works at that branch.
        currentUser.EnsureCanAccess(po.BranchId);
        if (po.Status is not (PurchaseOrderStatus.Sent or PurchaseOrderStatus.PartialReceived))
            throw new BusinessRuleException($"Cannot receive against a purchase order that is {po.Status}.");

        await using var tx = await db.BeginTransactionAsync(ct);

        var unitIds = po.Lines.Select(l => l.UnitId).Distinct().ToList();
        var productIds = po.Lines.Select(l => l.ProductId).Distinct().ToList();
        var products = await db.Set<CloudRestaurent.Modules.Catalog.Domain.Product>()
            .Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var productUnitIds = products.ToDictionary(p => p.Key, p => p.Value.UnitId);
        // Held everywhere, not just here: a product has one cost across the business.
        var onHand = (await db.Set<StockBalance>().AsNoTracking()
                .Where(b => productIds.Contains(b.ProductId))
                .Select(b => new { b.ProductId, b.Quantity }).ToListAsync(ct))
            .GroupBy(b => b.ProductId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        var balances = await db.Set<StockBalance>()
            .Where(b => b.BranchId == po.BranchId && productIds.Contains(b.ProductId))
            .ToDictionaryAsync(b => b.ProductId, ct);
        var allUnitIds = unitIds.Concat(productUnitIds.Values).Distinct().ToList();
        var unitsById = await db.Set<Unit>().AsNoTracking()
            .Where(u => allUnitIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, ct);

        var grnBatchId = Guid.NewGuid();      // for GL idempotency
        var occurredAt = DateTimeOffset.UtcNow;
        decimal grnValue = 0m;
        // Where averaging can't carry the old value over exactly: stock sold before it arrived,
        // or held without a cost.
        decimal revalued = 0m, broughtIn = 0m;

        foreach (var input in request.Lines)
        {
            var line = po.Lines.FirstOrDefault(l => l.Id == input.LineId)
                ?? throw new BusinessRuleException($"Line {input.LineId} not on this PO.");

            try { line.RecordReceipt(input.Quantity); }
            catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

            // Convert receipt qty to product unit for the StockBalance update.
            if (!unitsById.TryGetValue(line.UnitId, out var lineUnit) ||
                !productUnitIds.TryGetValue(line.ProductId, out var prodUnitId) ||
                !unitsById.TryGetValue(prodUnitId, out var prodUnit))
                throw new BusinessRuleException($"Unit info missing for line {line.Id}.");

            var qtyInProductUnit = input.Quantity * lineUnit.ConversionFactor / prodUnit.ConversionFactor;

            db.Set<StockMovement>().Add(new StockMovement(
                Guid.NewGuid(), tenantId, po.BranchId, line.ProductId, line.UnitId,
                StockMovementType.Purchase, input.Quantity, qtyInProductUnit,
                reference: po.Number,
                notes: $"GRN against {po.Number}",
                occurredAt,
                contactId: po.SupplierId));

            if (!balances.TryGetValue(line.ProductId, out var balance))
            {
                balance = new StockBalance(Guid.NewGuid(), tenantId, po.BranchId, line.ProductId);
                db.Set<StockBalance>().Add(balance);
                balances[line.ProductId] = balance;
            }
            balance.Apply(qtyInProductUnit, occurredAt);

            // Weighted average cost. Stock at or below zero has nothing to average with, so
            // the new price simply becomes the cost.
            var entry = db.Entry(products[line.ProductId]);
            var held = Math.Max(0m, onHand.GetValueOrDefault(line.ProductId));
            var product = products[line.ProductId];
            var oldCost = Modules.Catalog.Domain.StockCost.Of(
                (decimal?)entry.Property("CostPriceAmount").CurrentValue, product.BasePrice.Amount, product.IsSold);
            var paid = line.UnitCost * prodUnit.ConversionFactor / lineUnit.ConversionFactor;
            var newCost = oldCost > 0 && held > 0
                ? (held * oldCost + qtyInProductUnit * paid) / (held + qtyInProductUnit)
                : paid;
            if (newCost > 0)
            {
                entry.Property("CostPriceAmount").CurrentValue = Math.Round(newCost, 4);
                entry.Property("CostPriceCurrency").CurrentValue = po.Currency;
            }
            var before = onHand.GetValueOrDefault(line.ProductId);
            onHand[line.ProductId] = before + qtyInProductUnit;
            var change = (before + qtyInProductUnit) * (newCost > 0 ? Math.Round(newCost, 4) : oldCost)
                - before * oldCost - Math.Round(input.Quantity * line.UnitCost, 4);
            if (oldCost == 0 && before > 0) broughtIn += change; else revalued += change;

            grnValue += Math.Round(input.Quantity * line.UnitCost, 4);
        }

        po.ApplyReceived();
        await db.SaveChangesAsync(ct);

        // GL: debit Inventory, credit AP for the GRN value
        if (grnValue > 0)
        {
            await ledger.PostGoodsReceiptAsync(
                tenantId, po.Id, grnBatchId, grnValue, po.Currency, occurredAt, ct);
        }

        await ledger.PostStockValueChangeAsync(tenantId, po.Id, broughtIn, true, $"Stock valued on {po.Number}", ct);
        await ledger.PostStockValueChangeAsync(tenantId, po.Id, revalued, false, $"Cost changed on {po.Number}", ct);

        // Every delivery is owed for when it arrives, whether or not the rest ever comes. An
        // order part-received before bills worked this way catches up here.
        var billed = (await db.Set<SupplierBill>().AsNoTracking()
                .Where(b => b.PurchaseOrderId == po.Id && b.Status != SupplierBillStatus.Cancelled)
                .Select(b => b.ExpectedAmount ?? b.Amount).ToListAsync(ct)).Sum();
        var toBill = po.Lines.Sum(l => Math.Round(l.ReceivedQuantity * l.UnitCost, 4)) - billed;
        if (toBill > 0)
        {
            var seq = await db.Set<SupplierBill>().CountAsync(ct) + 1;
            var bill = new SupplierBill(
                Guid.NewGuid(), tenantId, po.SupplierId, po.Id, po.BranchId,
                $"BILL-{seq:D5}", request.SupplierBillReference,
                request.BillDate ?? DateOnly.FromDateTime(DateTime.UtcNow),
                request.DueDate, toBill, po.Currency, null);

            // Matches by construction. If the supplier's own invoice says something else the
            // user edits the bill amount and re-runs the match.
            bill.RecordMatch(toBill, tolerance: 0.01m, userId: Guid.Empty, overrideReason: null);
            db.Set<SupplierBill>().Add(bill);
            await db.SaveChangesAsync(ct);

            await SupplierAccount.ApplyCreditAsync(
                db, ledger, tenantId, po.SupplierId, currentUser.UserId ?? Guid.Empty, ct);
        }

        if (tx is not null) await tx.CommitAsync(ct);

        return await mediator.Send(new GetPurchaseOrderByIdQuery(po.Id), ct);
    }
}
