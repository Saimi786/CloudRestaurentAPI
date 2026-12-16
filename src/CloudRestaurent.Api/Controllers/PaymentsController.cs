using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Modules.Contacts.Application.Payments;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Application.Payments;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

/// <summary>
/// Money paid to suppliers, recorded against the supplier rather than bill by bill.
/// A payment is spread over the supplier's open bills, oldest first unless the caller
/// says otherwise, so paying 25 against a 100 bill leaves 75 outstanding.
/// </summary>
[ApiController]
[Authorize]
[Route("api/v1/supplier-payments")]
public sealed class SupplierPaymentsController(IMediator mediator) : ControllerBase
{
    /// <summary>Suppliers we still owe money to, biggest first.</summary>
    [HttpGet("balances")]
    public async Task<ActionResult<IReadOnlyList<SupplierBalanceRowDto>>> Balances(
        [FromQuery] bool onlyWithBalance = true, CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetSupplierBalancesQuery(onlyWithBalance), ct));

    /// <summary>One supplier's open bills and total payable.</summary>
    [HttpGet("payable/{supplierId:guid}")]
    public async Task<ActionResult<SupplierPayableDto>> Payable(
        Guid supplierId, CancellationToken ct) =>
        Ok(await mediator.Send(new GetSupplierPayableQuery(supplierId), ct));

    /// <summary>One supplier's account: every bill, payment and return with a running balance.</summary>
    [HttpGet("statement/{supplierId:guid}")]
    public async Task<ActionResult<SupplierStatementDto>> Statement(
        Guid supplierId, CancellationToken ct) =>
        Ok(await mediator.Send(new GetSupplierStatementQuery(supplierId), ct));

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ContactPaymentDto>>> History(
        [FromQuery] Guid? contactId, [FromQuery] int take = 100, CancellationToken ct = default) =>
        Ok(await mediator.Send(
            new GetContactPaymentsQuery(contactId, ContactPaymentDirection.Out, take), ct));

    public sealed record RecordSupplierPaymentBody(
        Guid SupplierId,
        decimal Amount,
        ContactPaymentMethod Method,
        string? Reference,
        DateOnly? PaidOn,
        string? Notes,
        IReadOnlyList<SupplierPaymentAllocationInput>? Allocations);

    [HttpPost]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager}")]
    public async Task<ActionResult<ContactPaymentDto>> Record(
        [FromBody] RecordSupplierPaymentBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new RecordSupplierPaymentCommand(
            body.SupplierId, body.Amount, body.Method, body.Reference,
            body.PaidOn, body.Notes, body.Allocations), ct));
}

/// <summary>
/// Money collected from customers, recorded against the customer's running balance.
/// </summary>
[ApiController]
[Authorize]
[Route("api/v1/customer-payments")]
public sealed class CustomerPaymentsController(IMediator mediator) : ControllerBase
{
    /// <summary>Customers who still owe us money.</summary>
    [HttpGet("balances")]
    public async Task<ActionResult<IReadOnlyList<CustomerBalanceRowDto>>> Balances(
        [FromQuery] bool onlyWithBalance = true, CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetCustomerBalancesQuery(onlyWithBalance), ct));

    [HttpGet("receivable/{customerId:guid}")]
    public async Task<ActionResult<CustomerReceivableDto>> Receivable(
        Guid customerId, CancellationToken ct) =>
        Ok(await mediator.Send(new GetCustomerReceivableQuery(customerId), ct));

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ContactPaymentDto>>> History(
        [FromQuery] Guid? contactId, [FromQuery] int take = 100, CancellationToken ct = default) =>
        Ok(await mediator.Send(
            new GetContactPaymentsQuery(contactId, ContactPaymentDirection.In, take), ct));

    public sealed record RecordCustomerReceiptBody(
        Guid CustomerId,
        decimal Amount,
        ContactPaymentMethod Method,
        string? Reference,
        DateOnly? PaidOn,
        string? Notes);

    [HttpPost]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier}")]
    public async Task<ActionResult<ContactPaymentDto>> Record(
        [FromBody] RecordCustomerReceiptBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new RecordCustomerReceiptCommand(
            body.CustomerId, body.Amount, body.Method, body.Reference,
            body.PaidOn, body.Notes), ct));
}
