using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Common;
using CloudRestaurent.Modules.Contacts.Application.Payments;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Inventory.Application.Payments;

// =====================================================================================
// DTOs
// =====================================================================================

/// <summary>One open bill, and what is still owed on it.</summary>
public sealed record PayableBillDto(
    Guid BillId,
    string Number,
    string? SupplierBillReference,
    DateOnly BillDate,
    DateOnly? DueDate,
    decimal Amount,
    decimal PaidAmount,
    decimal Outstanding,
    string Currency,
    bool IsOverdue);

/// <summary>What a supplier is owed in total, and the bills making it up.</summary>
public sealed record SupplierPayableDto(
    Guid SupplierId,
    string SupplierName,
    string Currency,
    decimal OpeningBalance,
    decimal BillsOutstanding,
    decimal TotalPayable,
    IReadOnlyList<PayableBillDto> Bills);

/// <summary>A row in the "who do we owe" picker.</summary>
public sealed record SupplierBalanceRowDto(
    Guid SupplierId,
    string SupplierName,
    string? Phone,
    string Currency,
    decimal OpeningBalance,
    decimal BillsOutstanding,
    decimal TotalPayable,
    int OpenBillCount,
    int OverdueBillCount);

// =====================================================================================
// Queries
// =====================================================================================

public sealed record GetSupplierPayableQuery(Guid SupplierId) : IRequest<SupplierPayableDto>;

public sealed class GetSupplierPayableHandler(IAppDbContext db)
    : IRequestHandler<GetSupplierPayableQuery, SupplierPayableDto>
{
    public async Task<SupplierPayableDto> Handle(GetSupplierPayableQuery request, CancellationToken ct)
    {
        var supplier = await db.Set<Customer>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.SupplierId, ct)
            ?? throw new NotFoundException("Contact", request.SupplierId);

        var bills = await db.Set<SupplierBill>().AsNoTracking()
            .Where(b => b.SupplierId == request.SupplierId
                     && (b.Status == SupplierBillStatus.Open || b.Status == SupplierBillStatus.PartiallyPaid))
            .OrderBy(b => b.BillDate).ThenBy(b => b.CreatedAt)
            .Select(b => new
            {
                b.Id, b.Number, b.SupplierBillReference, b.BillDate, b.DueDate,
                b.Amount, b.PaidAmount, b.Currency
            })
            .ToListAsync(ct);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var rows = bills.Select(b => new PayableBillDto(
            b.Id, b.Number, b.SupplierBillReference, b.BillDate, b.DueDate,
            b.Amount, b.PaidAmount, Math.Max(0, b.Amount - b.PaidAmount), b.Currency,
            b.DueDate.HasValue && b.DueDate.Value < today)).ToList();

        var billsOutstanding = rows.Sum(r => r.Outstanding);

        // Payments not tied to a bill pay down the opening balance carried over at
        // migration time, so subtract them from it rather than from the bills.
        var unallocated = await UnallocatedAsync(db, request.SupplierId, ct);
        var opening = Math.Max(0, supplier.OpeningBalance.Amount - unallocated);

        var currency = rows.FirstOrDefault()?.Currency
            ?? supplier.OpeningBalance.Currency;

        return new SupplierPayableDto(
            supplier.Id, supplier.SupplierBusinessName ?? supplier.FullName, currency,
            opening, billsOutstanding, opening + billsOutstanding, rows);
    }

    internal static async Task<decimal> UnallocatedAsync(IAppDbContext db, Guid contactId, CancellationToken ct)
    {
        var payments = await db.Set<ContactPayment>().AsNoTracking()
            .Where(p => p.ContactId == contactId && p.Direction == ContactPaymentDirection.Out)
            .Select(p => new { Amount = p.Amount.Amount, p.AllocatedAmount })
            .ToListAsync(ct);
        return payments.Sum(p => Math.Max(0, p.Amount - p.AllocatedAmount));
    }
}

/// <summary>Every supplier we still owe something to — the payment screen's picker.</summary>
public sealed record GetSupplierBalancesQuery(bool OnlyWithBalance = true)
    : IRequest<IReadOnlyList<SupplierBalanceRowDto>>;

public sealed class GetSupplierBalancesHandler(IAppDbContext db)
    : IRequestHandler<GetSupplierBalancesQuery, IReadOnlyList<SupplierBalanceRowDto>>
{
    public async Task<IReadOnlyList<SupplierBalanceRowDto>> Handle(
        GetSupplierBalancesQuery request, CancellationToken ct)
    {
        var suppliers = await db.Set<Customer>().AsNoTracking()
            .Where(c => c.IsActive && (c.Type == ContactType.Supplier || c.Type == ContactType.Both))
            .Select(c => new
            {
                c.Id,
                Name = c.SupplierBusinessName ?? c.FullName,
                c.Phone,
                Opening = c.OpeningBalance.Amount,
                OpeningCurrency = c.OpeningBalance.Currency
            })
            .ToListAsync(ct);

        var ids = suppliers.Select(s => s.Id).ToList();

        var openBills = await db.Set<SupplierBill>().AsNoTracking()
            .Where(b => ids.Contains(b.SupplierId)
                     && (b.Status == SupplierBillStatus.Open || b.Status == SupplierBillStatus.PartiallyPaid))
            .Select(b => new { b.SupplierId, b.Amount, b.PaidAmount, b.Currency, b.DueDate })
            .ToListAsync(ct);

        var unallocatedByContact = (await db.Set<ContactPayment>().AsNoTracking()
            .Where(p => ids.Contains(p.ContactId) && p.Direction == ContactPaymentDirection.Out)
            .Select(p => new { p.ContactId, Amount = p.Amount.Amount, p.AllocatedAmount })
            .ToListAsync(ct))
            .GroupBy(p => p.ContactId)
            .ToDictionary(g => g.Key, g => g.Sum(p => Math.Max(0, p.Amount - p.AllocatedAmount)));

        var today = DateOnly.FromDateTime(DateTime.Today);
        var result = new List<SupplierBalanceRowDto>();

        foreach (var s in suppliers)
        {
            var mine = openBills.Where(b => b.SupplierId == s.Id).ToList();
            var outstanding = mine.Sum(b => Math.Max(0, b.Amount - b.PaidAmount));
            var opening = Math.Max(0, s.Opening - unallocatedByContact.GetValueOrDefault(s.Id));
            var total = opening + outstanding;

            if (request.OnlyWithBalance && total <= 0.0001m) continue;

            result.Add(new SupplierBalanceRowDto(
                s.Id, s.Name, s.Phone,
                mine.FirstOrDefault()?.Currency ?? s.OpeningCurrency,
                opening, outstanding, total,
                mine.Count,
                mine.Count(b => b.DueDate.HasValue && b.DueDate.Value < today)));
        }

        return result.OrderByDescending(r => r.TotalPayable).ToList();
    }
}

// =====================================================================================
// Command
// =====================================================================================

public sealed record SupplierPaymentAllocationInput(Guid BillId, decimal Amount);

/// <summary>
/// Record one payment to a supplier and spread it over their open bills.
///
/// This is the "pay the supplier, not the invoice" flow: buy 100, pay 25 now, and the
/// supplier is left owing 75 — without the user opening each bill to add a payment.
/// Leave <paramref name="Allocations"/> empty to settle oldest bill first.
/// </summary>
public sealed record RecordSupplierPaymentCommand(
    Guid SupplierId,
    decimal Amount,
    ContactPaymentMethod Method,
    string? Reference,
    DateOnly? PaidOn,
    string? Notes,
    IReadOnlyList<SupplierPaymentAllocationInput>? Allocations) : IRequest<ContactPaymentDto>;

public sealed class RecordSupplierPaymentValidator : AbstractValidator<RecordSupplierPaymentCommand>
{
    public RecordSupplierPaymentValidator()
    {
        RuleFor(x => x.SupplierId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0).WithMessage("Enter an amount greater than zero.");
        RuleFor(x => x.Method).IsInEnum();
        RuleFor(x => x.Reference).MaximumLength(120);
        RuleFor(x => x.Notes).MaximumLength(1000);
    }
}

public sealed class RecordSupplierPaymentHandler(
    IAppDbContext db, ICurrentUser user, ITenantContext tenant, ILedgerPoster ledger)
    : IRequestHandler<RecordSupplierPaymentCommand, ContactPaymentDto>
{
    public async Task<ContactPaymentDto> Handle(RecordSupplierPaymentCommand request, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new UnauthorizedException("No tenant in current context.");
        var userId = user.UserId ?? throw new UnauthorizedException("No authenticated user.");

        var supplier = await db.Set<Customer>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.SupplierId, ct)
            ?? throw new NotFoundException("Contact", request.SupplierId);

        if (supplier.Type is not (ContactType.Supplier or ContactType.Both))
            throw new BusinessRuleException($"{supplier.FullName} is not a supplier.");

        var bills = await db.Set<SupplierBill>().Include(b => b.Payments)
            .Where(b => b.SupplierId == request.SupplierId
                     && (b.Status == SupplierBillStatus.Open || b.Status == SupplierBillStatus.PartiallyPaid))
            .OrderBy(b => b.BillDate).ThenBy(b => b.CreatedAt)
            .ToListAsync(ct);

        var unallocatedSoFar = await GetSupplierPayableHandler.UnallocatedAsync(db, request.SupplierId, ct);
        var openingRemaining = Math.Max(0, supplier.OpeningBalance.Amount - unallocatedSoFar);
        var totalPayable = bills.Sum(b => b.Outstanding()) + openingRemaining;

        if (request.Amount > totalPayable + 0.0001m)
            throw new BusinessRuleException(
                $"Payment {request.Amount:0.00} is more than the {totalPayable:0.00} owed to this supplier.");

        // ---- work out where the money goes -------------------------------------
        var plan = new List<(SupplierBill Bill, decimal Amount)>();

        if (request.Allocations is { Count: > 0 })
        {
            foreach (var a in request.Allocations)
            {
                if (a.Amount <= 0) continue;
                var bill = bills.FirstOrDefault(b => b.Id == a.BillId)
                    ?? throw new BusinessRuleException($"Bill {a.BillId} is not open for this supplier.");
                if (a.Amount > bill.Outstanding() + 0.0001m)
                    throw new BusinessRuleException(
                        $"Allocating {a.Amount:0.00} to bill {bill.Number} exceeds its {bill.Outstanding():0.00} outstanding.");
                plan.Add((bill, a.Amount));
            }

            var allocated = plan.Sum(x => x.Amount);
            if (allocated > request.Amount + 0.0001m)
                throw new BusinessRuleException(
                    $"Allocations total {allocated:0.00}, which is more than the {request.Amount:0.00} paid.");
        }
        else
        {
            // Oldest bill first — the way a supplier statement is settled.
            var left = request.Amount;
            foreach (var bill in bills)
            {
                if (left <= 0.0001m) break;
                var take = Math.Min(left, bill.Outstanding());
                if (take <= 0) continue;
                plan.Add((bill, take));
                left -= take;
            }
        }

        var currency = bills.FirstOrDefault()?.Currency ?? supplier.OpeningBalance.Currency;

        var payment = new ContactPayment(
            Guid.NewGuid(), tenantId, supplier.Id, ContactPaymentDirection.Out,
            await NextNumberAsync(db, "PAY", ct),
            new Money(request.Amount, currency),
            request.Method, request.Reference,
            request.PaidOn ?? DateOnly.FromDateTime(DateTime.Today),
            null, request.Notes, userId);

        db.Set<ContactPayment>().Add(payment);

        var createdPaymentIds = new List<Guid>();
        var allocationRows = new List<PaymentAllocationDto>();

        foreach (var (bill, amount) in plan)
        {
            var billPayment = new SupplierBillPayment(
                Guid.NewGuid(), bill.Id, amount, MapMethod(request.Method),
                request.Reference, userId, DateTimeOffset.UtcNow, payment.Id);

            bill.AddPayment(billPayment);
            db.Set<SupplierBillPayment>().Add(billPayment);
            payment.RecordAllocation(amount);

            createdPaymentIds.Add(billPayment.Id);
            allocationRows.Add(new PaymentAllocationDto(bill.Id, bill.Number, amount));
        }

        await db.SaveChangesAsync(ct);

        // Each allocation posts its own balanced AP/cash pair, so the ledger stays right
        // whether the money settled one bill or five.
        foreach (var id in createdPaymentIds)
            await ledger.PostSupplierBillPaymentAsync(tenantId, id, ct);

        return new ContactPaymentDto(
            payment.Id, supplier.Id, supplier.SupplierBusinessName ?? supplier.FullName,
            payment.Direction, payment.Direction.ToString(),
            payment.Number, payment.Amount.Amount, payment.Amount.Currency,
            payment.AllocatedAmount, payment.Unallocated(),
            payment.Method, payment.Method.ToString(),
            payment.Reference, payment.PaidOn, payment.Notes,
            payment.CreatedAt, allocationRows);
    }

    /// <summary>
    /// SupplierBillPayment carries its own narrower method enum; the two share values
    /// for the four methods it knows, and a cheque settles into the bank like a transfer.
    /// </summary>
    private static SupplierBillPaymentMethod MapMethod(ContactPaymentMethod m) => m switch
    {
        ContactPaymentMethod.Cash => SupplierBillPaymentMethod.Cash,
        ContactPaymentMethod.Card => SupplierBillPaymentMethod.Card,
        ContactPaymentMethod.BankTransfer => SupplierBillPaymentMethod.BankTransfer,
        ContactPaymentMethod.Wallet => SupplierBillPaymentMethod.Wallet,
        ContactPaymentMethod.Cheque => SupplierBillPaymentMethod.BankTransfer,
        _ => SupplierBillPaymentMethod.Cash
    };

    /// <summary>
    /// Next number from the highest suffix in use rather than a row count, so deleting or
    /// voiding a payment can't hand the next one a number that already exists. The unique
    /// (TenantId, Number) index is the backstop if two tills race.
    /// </summary>
    internal static async Task<string> NextNumberAsync(IAppDbContext db, string prefix, CancellationToken ct)
    {
        var existing = await db.Set<ContactPayment>().AsNoTracking()
            .Where(p => p.Number.StartsWith(prefix))
            .Select(p => p.Number)
            .ToListAsync(ct);

        var max = 0;
        foreach (var n in existing)
        {
            var tail = n[(prefix.Length + 1)..];
            if (int.TryParse(tail, out var v) && v > max) max = v;
        }
        return $"{prefix}-{max + 1:D5}";
    }
}

// =====================================================================================
// History
// =====================================================================================

public sealed class GetContactPaymentsHandler(IAppDbContext db)
    : IRequestHandler<GetContactPaymentsQuery, IReadOnlyList<ContactPaymentDto>>
{
    public async Task<IReadOnlyList<ContactPaymentDto>> Handle(
        GetContactPaymentsQuery request, CancellationToken ct)
    {
        var q = db.Set<ContactPayment>().AsNoTracking();
        if (request.ContactId.HasValue) q = q.Where(p => p.ContactId == request.ContactId.Value);
        if (request.Direction.HasValue) q = q.Where(p => p.Direction == request.Direction.Value);

        var rows = await (
            from p in q.OrderByDescending(p => p.PaidOn).ThenByDescending(p => p.CreatedAt).Take(request.Take)
            join c in db.Set<Customer>().AsNoTracking() on p.ContactId equals c.Id
            select new
            {
                p.Id, p.ContactId,
                ContactName = c.SupplierBusinessName ?? c.FullName,
                p.Direction, p.Number,
                Amount = p.Amount.Amount, Currency = p.Amount.Currency,
                p.AllocatedAmount, p.Method, p.Reference, p.PaidOn, p.Notes, p.CreatedAt
            }).ToListAsync(ct);

        var ids = rows.Select(r => r.Id).ToList();

        // Allocations, so a payment can show which bills it settled.
        var allocations = await (
            from sp in db.Set<SupplierBillPayment>().AsNoTracking()
            where sp.ContactPaymentId != null && ids.Contains(sp.ContactPaymentId!.Value)
            join b in db.Set<SupplierBill>().AsNoTracking() on sp.BillId equals b.Id
            select new { PaymentId = sp.ContactPaymentId!.Value, b.Id, b.Number, sp.Amount })
            .ToListAsync(ct);

        return rows.Select(r => new ContactPaymentDto(
            r.Id, r.ContactId, r.ContactName,
            r.Direction, r.Direction.ToString(),
            r.Number, r.Amount, r.Currency,
            r.AllocatedAmount, Math.Max(0, r.Amount - r.AllocatedAmount),
            r.Method, r.Method.ToString(),
            r.Reference, r.PaidOn, r.Notes, r.CreatedAt,
            allocations.Where(a => a.PaymentId == r.Id)
                .Select(a => new PaymentAllocationDto(a.Id, a.Number, a.Amount)).ToList()))
            .ToList();
    }
}
