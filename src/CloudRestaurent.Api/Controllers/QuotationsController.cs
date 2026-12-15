using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Modules.Sales.Application.Quotations;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/quotations")]
public sealed class QuotationsController(IMediator mediator) : ControllerBase
{
    private const string Writers = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier}";

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<QuotationSummaryDto>>> List(
        [FromQuery] Guid? branchId = null,
        [FromQuery] QuotationStatus? status = null,
        [FromQuery] Guid? customerId = null,
        [FromQuery] int limit = 200,
        CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetQuotationsQuery(branchId, status, customerId, limit), ct));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<QuotationDto>> Get(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new GetQuotationByIdQuery(id), ct));

    [HttpPost]
    [Authorize(Roles = Writers)]
    public async Task<ActionResult<QuotationDto>> Create(
        [FromBody] CreateQuotationCommand command, CancellationToken ct)
    {
        var dto = await mediator.Send(command, ct);
        return CreatedAtAction(nameof(Get), new { id = dto.Id }, dto);
    }

    public sealed record UpdateBody(
        Guid? CustomerId, DateOnly? ValidUntil, string? Notes, decimal DiscountAmount,
        IReadOnlyList<QuotationLineInput>? Lines);

    [HttpPut("{id:guid}")]
    [Authorize(Roles = Writers)]
    public async Task<ActionResult<QuotationDto>> Update(
        Guid id, [FromBody] UpdateBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new UpdateQuotationCommand(
            id, body.CustomerId, body.ValidUntil, body.Notes, body.DiscountAmount, body.Lines ?? []), ct));

    public sealed record ConvertBody(OrderType? Type);

    /// <summary>Turn the quotation into an open sale at the quoted prices.</summary>
    [HttpPost("{id:guid}/convert")]
    [Authorize(Roles = Writers)]
    public async Task<ActionResult<QuotationConversionDto>> Convert(
        Guid id, [FromBody] ConvertBody? body, CancellationToken ct) =>
        Ok(await mediator.Send(new ConvertQuotationCommand(id, body?.Type ?? OrderType.Takeaway), ct));

    [HttpPost("{id:guid}/cancel")]
    [Authorize(Roles = Writers)]
    public async Task<ActionResult<QuotationDto>> Cancel(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new CancelQuotationCommand(id), ct));
}
