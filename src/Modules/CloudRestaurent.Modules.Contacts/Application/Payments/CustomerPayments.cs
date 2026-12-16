using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Common;
using CloudRestaurent.Modules.Contacts.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Contacts.Application.Payments;

// =====================================================================================
// Shared payment DTOs
//
// These live in Contacts, the lower module, so the supplier (A/P) side in Inventory can
// reuse them. Inventory may reference Contacts; the reverse would be a cycle.
// =====================================================================================

public sealed record PaymentAllocationDto(Guid BillId, string BillNumber, decimal Amount);

public sealed record ContactPaymentDto(
    Guid Id,
    Guid ContactId,
    string ContactName,
    ContactPaymentDirection Direction,
    string DirectionName,
    string Number,
    decimal Amount,
    string Currency,
    decimal AllocatedAmount,
    decimal UnallocatedAmount,
    ContactPaymentMethod Method,
    string MethodName,
    string? Reference,
    DateOnly PaidOn,
    string? Notes,
    DateTimeOffset CreatedAt,
    IReadOnlyList<PaymentAllocationDto> Allocations);

/// <summary>What a customer still owes us.</summary>
public sealed record CustomerReceivableDto(
    Guid CustomerId,
    string CustomerName,
    string? Phone,
    string Currency,
    decimal OpeningBalance,
    decimal Received,
    decimal TotalReceivable,
    decimal? CreditLimit,
    /// <summary>Unpaid balance across credit sales — what they took away without paying.</summary>
    decimal CreditSalesOutstanding = 0m,
    /// <summary>The credit sales making that up, newest first.</summary>
    IReadOnlyList<CreditSaleDto>? CreditSales = null);

/// <summary>One sale that went onto the customer's account.</summary>
public sealed record CreditSaleDto(
    Guid OrderId,
    string? OrderNumber,
    DateTimeOffset ClosedAt,
    decimal Total,
    decimal Paid,
    decimal Outstanding,
    /// <summary>Goods returned and taken off the account.</summary>
    decimal Returned = 0m);

// =====================================================================================
// Queries
// =====================================================================================

/// <summary>
/// A customer's outstanding balance.
///
/// Today the only thing that can put a customer in debt is the balance carried over when
/// they were created — POS orders are settled before they close, so there are no credit
/// sales yet. When invoicing on account arrives it adds to the same figure.
/// </summary>
public sealed record GetCustomerReceivableQuery(Guid CustomerId) : IRequest<CustomerReceivableDto>;

public sealed record CustomerBalanceRowDto(
    Guid CustomerId,
    string CustomerName,
    string? Phone,
    string Currency,
    decimal OpeningBalance,
    decimal Received,
    decimal TotalReceivable);

/// <summary>Customers who still owe us — the receipt screen's picker.</summary>
public sealed record GetCustomerBalancesQuery(bool OnlyWithBalance = true)
    : IRequest<IReadOnlyList<CustomerBalanceRowDto>>;

// =====================================================================================
// Command
// =====================================================================================

/// <summary>
/// Record money collected from a customer against their running balance, from one form,
/// rather than hunting down individual documents.
/// </summary>
public sealed record RecordCustomerReceiptCommand(
    Guid CustomerId,
    decimal Amount,
    ContactPaymentMethod Method,
    string? Reference,
    DateOnly? PaidOn,
    string? Notes) : IRequest<ContactPaymentDto>;

public sealed class RecordCustomerReceiptValidator : AbstractValidator<RecordCustomerReceiptCommand>
{
    public RecordCustomerReceiptValidator()
    {
        RuleFor(x => x.CustomerId).NotEmpty();
        RuleFor(x => x.Amount).GreaterThan(0).WithMessage("Enter an amount greater than zero.");
        RuleFor(x => x.Method).IsInEnum();
        RuleFor(x => x.Reference).MaximumLength(120);
        RuleFor(x => x.Notes).MaximumLength(1000);
    }
}

/// <summary>Payment history for a contact, either direction.</summary>
public sealed record GetContactPaymentsQuery(
    Guid? ContactId, ContactPaymentDirection? Direction, int Take = 100)
    : IRequest<IReadOnlyList<ContactPaymentDto>>;
