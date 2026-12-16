using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Common;
using CloudRestaurent.Modules.Contacts.Application.Payments;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Sales.Application.Commands;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Receivables;

// =====================================================================================
// What customers owe us.
//
// The DTOs and the query/command records live in Contacts, so the A/P side can share
// them — but the answer depends on Orders, and Contacts sits below Sales and must not
// reference it. So the handlers live here, where both are in view.
// =====================================================================================

public sealed class GetCustomerReceivableHandler(IAppDbContext db)
    : IRequestHandler<GetCustomerReceivableQuery, CustomerReceivableDto>
{
    public async Task<CustomerReceivableDto> Handle(GetCustomerReceivableQuery request, CancellationToken ct)
    {
        var customer = await db.Set<Customer>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.CustomerId, ct)
            ?? throw new NotFoundException("Contact", request.CustomerId);

        var received = await ReceivedAsync(db, request.CustomerId, ct);
        var creditLimit = await db.Set<Customer>().AsNoTracking()
            .Where(c => c.Id == request.CustomerId)
            .Select(c => EF.Property<decimal?>(c, "CreditLimitAmount"))
            .FirstOrDefaultAsync(ct);

        var opening = customer.OpeningBalance.Amount;
        var creditSales = await CreditSalesAsync(db, [customer.Id], ct);
        var charged = creditSales.Sum(c => c.Outstanding);

        return new CustomerReceivableDto(
            customer.Id, customer.FullName, customer.Phone,
            customer.OpeningBalance.Currency,
            opening, received,
            Math.Max(0, opening + charged - received),
            creditLimit, charged, creditSales);
    }

    internal static async Task<decimal> ReceivedAsync(IAppDbContext db, Guid contactId, CancellationToken ct)
    {
        var amounts = await db.Set<ContactPayment>().AsNoTracking()
            .Where(p => p.ContactId == contactId && p.Direction == ContactPaymentDirection.In)
            .Select(p => p.Amount.Amount)
            .ToListAsync(ct);
        return amounts.Sum();
    }

    /// <summary>
    /// Sales that closed on the customer's account, with what's still owed on each.
    /// Queried by shape rather than by referencing the Sales module's Order type directly —
    /// Contacts sits below Sales and must not depend on it.
    /// </summary>
    internal static async Task<List<CreditSaleDto>> CreditSalesAsync(
        IAppDbContext db, IReadOnlyCollection<Guid> customerIds, CancellationToken ct)
    {
        if (customerIds.Count == 0) return [];

        var orders = await db.Set<Order>().AsNoTracking()
            .Where(o => o.IsCreditSale && o.CustomerId != null && customerIds.Contains(o.CustomerId.Value))
            .Select(o => new { o.Id, o.CustomerId, o.OrderNumber, o.ClosedAt, o.GrandTotalAmount })
            .ToListAsync(ct);
        if (orders.Count == 0) return [];

        var ids = orders.Select(o => o.Id).ToList();
        var paid = (await db.Set<Payment>().AsNoTracking()
                .Where(p => ids.Contains(p.OrderId))
                .Select(p => new { p.OrderId, p.Amount.Amount })
                .ToListAsync(ct))
            .GroupBy(p => p.OrderId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        var credited = await CloseOrderHandler.CreditedByOrderAsync(db, ids, ct);

        return orders
            .Select(o =>
            {
                var p = paid.GetValueOrDefault(o.Id);
                var back = credited.GetValueOrDefault(o.Id);
                return new { o.CustomerId, Dto = new CreditSaleDto(
                    o.Id, o.OrderNumber, o.ClosedAt ?? default,
                    o.GrandTotalAmount, p, Math.Max(0, o.GrandTotalAmount - p - back), back) };
            })
            .Where(x => x.Dto.Outstanding > 0.0001m)
            .OrderByDescending(x => x.Dto.ClosedAt)
            .Select(x => x.Dto)
            .ToList();
    }

    /// <summary>Same, grouped per customer — for the list screen.</summary>
    internal static async Task<Dictionary<Guid, decimal>> CreditOutstandingByCustomerAsync(
        IAppDbContext db, IReadOnlyCollection<Guid> customerIds, CancellationToken ct)
    {
        if (customerIds.Count == 0) return [];

        var orders = await db.Set<Order>().AsNoTracking()
            .Where(o => o.IsCreditSale && o.CustomerId != null && customerIds.Contains(o.CustomerId.Value))
            .Select(o => new { o.Id, CustomerId = o.CustomerId!.Value, o.GrandTotalAmount })
            .ToListAsync(ct);
        if (orders.Count == 0) return [];

        var ids = orders.Select(o => o.Id).ToList();
        var paid = (await db.Set<Payment>().AsNoTracking()
                .Where(p => ids.Contains(p.OrderId))
                .Select(p => new { p.OrderId, p.Amount.Amount })
                .ToListAsync(ct))
            .GroupBy(p => p.OrderId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        var credited = await CloseOrderHandler.CreditedByOrderAsync(db, ids, ct);

        return orders
            .GroupBy(o => o.CustomerId)
            .ToDictionary(
                g => g.Key,
                g => g.Sum(o => Math.Max(0,
                    o.GrandTotalAmount - paid.GetValueOrDefault(o.Id) - credited.GetValueOrDefault(o.Id))));
    }
}


public sealed class GetCustomerBalancesHandler(IAppDbContext db)
    : IRequestHandler<GetCustomerBalancesQuery, IReadOnlyList<CustomerBalanceRowDto>>
{
    public async Task<IReadOnlyList<CustomerBalanceRowDto>> Handle(
        GetCustomerBalancesQuery request, CancellationToken ct)
    {
        var customers = await db.Set<Customer>().AsNoTracking()
            .Where(c => c.Type == ContactType.Customer || c.Type == ContactType.Both)
            .Select(c => new
            {
                c.Id, c.FullName, c.Phone, c.IsActive,
                Opening = c.OpeningBalance.Amount,
                Currency = c.OpeningBalance.Currency
            })
            .ToListAsync(ct);

        var ids = customers.Select(c => c.Id).ToList();

        var receivedByContact = (await db.Set<ContactPayment>().AsNoTracking()
            .Where(p => ids.Contains(p.ContactId) && p.Direction == ContactPaymentDirection.In)
            .Select(p => new { p.ContactId, Amount = p.Amount.Amount })
            .ToListAsync(ct))
            .GroupBy(p => p.ContactId)
            .ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));

        // Unpaid credit sales are the other half of what a customer owes.
        var chargedByContact = await GetCustomerReceivableHandler.CreditOutstandingByCustomerAsync(db, ids, ct);

        // Someone who was deactivated still owes what they owe; they only drop off once it is nil.
        var active = customers.Where(c => c.IsActive).Select(c => c.Id).ToHashSet();
        var rows = customers.Select(c =>
        {
            var received = receivedByContact.GetValueOrDefault(c.Id);
            var charged = chargedByContact.GetValueOrDefault(c.Id);
            return new CustomerBalanceRowDto(
                c.Id, c.FullName, c.Phone, c.Currency,
                c.Opening, received, Math.Max(0, c.Opening + charged - received));
        }).Where(r => r.TotalReceivable > 0.0001m || active.Contains(r.CustomerId));

        if (request.OnlyWithBalance)
            rows = rows.Where(r => r.TotalReceivable > 0.0001m);

        return rows.OrderByDescending(r => r.TotalReceivable).ToList();
    }
}


public sealed class RecordCustomerReceiptHandler(
    IAppDbContext db, ICurrentUser user, ITenantContext tenant, ILedgerPoster ledger)
    : IRequestHandler<RecordCustomerReceiptCommand, ContactPaymentDto>
{
    public async Task<ContactPaymentDto> Handle(RecordCustomerReceiptCommand request, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new UnauthorizedException("No tenant in current context.");
        var userId = user.UserId ?? throw new UnauthorizedException("No authenticated user.");

        var customer = await db.Set<Customer>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == request.CustomerId, ct)
            ?? throw new NotFoundException("Contact", request.CustomerId);

        if (customer.Type is not (ContactType.Customer or ContactType.Both))
            throw new BusinessRuleException($"{customer.FullName} is not a customer.");

        var received = await GetCustomerReceivableHandler.ReceivedAsync(db, customer.Id, ct);
        var creditSales = await GetCustomerReceivableHandler.CreditSalesAsync(db, [customer.Id], ct);
        var outstanding = Math.Max(0,
            customer.OpeningBalance.Amount + creditSales.Sum(c => c.Outstanding) - received);

        if (request.Amount > outstanding + 0.0001m)
            throw new BusinessRuleException(
                $"Receipt {request.Amount:0.00} is more than the {outstanding:0.00} this customer owes.");

        var payment = new ContactPayment(
            Guid.NewGuid(), tenantId, customer.Id, ContactPaymentDirection.In,
            await NextNumberAsync(db, "RCP", ct),
            new Money(request.Amount, customer.OpeningBalance.Currency),
            request.Method, request.Reference,
            request.PaidOn ?? DateOnly.FromDateTime(DateTime.Today),
            null, request.Notes, userId);

        db.Set<ContactPayment>().Add(payment);

        // Cash taken at the till is in the drawer, so the shift has to expect it.
        if (request.Method == ContactPaymentMethod.Cash)
        {
            var shift = await db.Set<CashRegisterShift>()
                .FirstOrDefaultAsync(s => s.Status == ShiftStatus.Open && s.OpenedByUserId == userId, ct);
            if (shift is not null)
                db.Set<CashRegisterShiftMovement>().Add(shift.RecordMovement(
                    ShiftMovementType.CashIn, request.Amount, payment.Id, payment.Number,
                    $"Received from {customer.FullName}"));
        }

        await db.SaveChangesAsync(ct);

        // Debit cash/bank, credit Accounts Receivable.
        await ledger.PostContactReceiptAsync(tenantId, payment.Id, ct);

        return new ContactPaymentDto(
            payment.Id, customer.Id, customer.FullName,
            payment.Direction, payment.Direction.ToString(),
            payment.Number, payment.Amount.Amount, payment.Amount.Currency,
            payment.AllocatedAmount, payment.Unallocated(),
            payment.Method, payment.Method.ToString(),
            payment.Reference, payment.PaidOn, payment.Notes,
            payment.CreatedAt, []);
    }

    /// <summary>
    /// Next number from the highest suffix in use rather than a row count, so a deleted
    /// payment can't hand the next one a number that already exists. The unique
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

