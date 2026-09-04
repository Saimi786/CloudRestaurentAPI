using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Modules.Inventory.Application.PurchaseReturns.Commands;
using CloudRestaurent.Modules.Inventory.Application.PurchaseReturns.Dtos;
using CloudRestaurent.Modules.Inventory.Application.PurchaseReturns.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/purchase-returns")]
public sealed class PurchaseReturnsController(IMediator mediator) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PurchaseReturnListItemDto>>> List(
        [FromQuery] Guid? branchId,
        [FromQuery] Guid? supplierId,
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromQuery] int take = 200,
        CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetPurchaseReturnsQuery(branchId, supplierId, from, to, take), ct));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<PurchaseReturnDto>> Get(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new GetPurchaseReturnByIdQuery(id), ct));

    [HttpPost]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.InventoryManager}")]
    public async Task<ActionResult<PurchaseReturnDto>> Record(
        [FromBody] RecordPurchaseReturnCommand command,
        CancellationToken ct)
    {
        var dto = await mediator.Send(command, ct);
        return CreatedAtAction(nameof(Get), new { id = dto.Id }, dto);
    }
}
