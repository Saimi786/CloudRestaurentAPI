using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Modules.Sales.Application.OnlineOrdering;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

/// <summary>Staff side of guest ordering: the incoming queue and the on/off switch.</summary>
[ApiController]
[Authorize]
[RequiresVertical(BusinessType.Restaurant)]
[Route("api/v1/online-orders")]
public sealed class OnlineOrdersController(IMediator mediator) : ControllerBase
{
    private const string Staff =
        $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}";

    [HttpGet]
    [Authorize(Roles = Staff)]
    public async Task<ActionResult<IReadOnlyList<OnlineOrderRequestDto>>> List(
        [FromQuery] Guid? branchId = null, [FromQuery] bool pendingOnly = true, CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetOnlineOrderRequestsQuery(branchId, pendingOnly), ct));

    [HttpPost("{id:guid}/accept")]
    [Authorize(Roles = Staff)]
    public async Task<ActionResult<OnlineOrderRequestDto>> Accept(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new AcceptOnlineOrderCommand(id), ct));

    public sealed record RejectBody(string? Reason);

    [HttpPost("{id:guid}/reject")]
    [Authorize(Roles = Staff)]
    public async Task<ActionResult<OnlineOrderRequestDto>> Reject(
        Guid id, [FromBody] RejectBody? body, CancellationToken ct) =>
        Ok(await mediator.Send(new RejectOnlineOrderCommand(id, body?.Reason), ct));

    [HttpGet("settings")]
    public async Task<ActionResult<OnlineOrderingSettingsDto>> Settings(CancellationToken ct) =>
        Ok(await mediator.Send(new GetOnlineOrderingSettingsQuery(), ct));

    public sealed record SettingsBody(bool Enabled);

    [HttpPut("settings")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager}")]
    public async Task<ActionResult<OnlineOrderingSettingsDto>> SetSettings(
        [FromBody] SettingsBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SetOnlineOrderingCommand(body.Enabled), ct));
}
