using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Modules.Sales.Application.Commands;
using CloudRestaurent.Modules.Sales.Application.Deliveries;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/deliveries")]
public sealed class DeliveriesController(IMediator mediator, ICurrentUser currentUser) : ControllerBase
{
    private const string Dispatchers = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier}";
    private const string DispatchersAndRiders = $"{Dispatchers},{AppRoles.Rider}";

    /// <summary>The dispatch board: a branch's deliveries, live ones only unless asked otherwise.</summary>
    [HttpGet]
    [Authorize(Roles = Dispatchers)]
    public async Task<ActionResult<IReadOnlyList<DeliveryDto>>> List(
        [FromQuery] Guid? branchId = null,
        [FromQuery] bool activeOnly = true,
        [FromQuery] Guid? riderId = null,
        CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetDeliveriesQuery(branchId, activeOnly, riderId), ct));

    /// <summary>The signed-in rider's own run. This is the endpoint a rider app reads.</summary>
    [HttpGet("mine")]
    public async Task<ActionResult<IReadOnlyList<DeliveryDto>>> Mine(
        [FromQuery] bool activeOnly = true, CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetDeliveriesQuery(null, activeOnly, currentUser.UserId ?? Guid.Empty), ct));

    /// <summary>Riders who can be given a delivery at this branch.</summary>
    [HttpGet("riders")]
    [Authorize(Roles = Dispatchers)]
    public async Task<ActionResult<IReadOnlyList<ServiceStaffDto>>> Riders(
        [FromQuery] Guid branchId, CancellationToken ct) =>
        Ok(await mediator.Send(new GetServiceStaffQuery(branchId, [AppRoles.Rider]), ct));

    public sealed record AssignBody(Guid? RiderId);

    /// <summary>Give the delivery to a rider, or take it back with a null rider.</summary>
    [HttpPost("{id:guid}/assign")]
    [Authorize(Roles = Dispatchers)]
    public async Task<ActionResult<DeliveryDto>> Assign(
        Guid id, [FromBody] AssignBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new AssignDeliveryRiderCommand(id, body.RiderId, AppRoles.Rider), ct));

    [HttpPost("{id:guid}/pick-up")]
    [Authorize(Roles = DispatchersAndRiders)]
    public Task<ActionResult<DeliveryDto>> PickUp(Guid id, CancellationToken ct) =>
        Change(id, DeliveryAction.PickUp, null, ct);

    [HttpPost("{id:guid}/delivered")]
    [Authorize(Roles = DispatchersAndRiders)]
    public Task<ActionResult<DeliveryDto>> Delivered(Guid id, CancellationToken ct) =>
        Change(id, DeliveryAction.Delivered, null, ct);

    public sealed record SettleBody(Modules.Sales.Domain.PaymentMethod Method);

    /// <summary>Take the money the rider collected and close the sale.</summary>
    [HttpPost("{id:guid}/settle")]
    [Authorize(Roles = Dispatchers)]
    public async Task<ActionResult<DeliveryDto>> Settle(Guid id, [FromBody] SettleBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SettleDeliveryCommand(id, body.Method), ct));

    public sealed record FailedBody(string? Reason);

    [HttpPost("{id:guid}/failed")]
    [Authorize(Roles = DispatchersAndRiders)]
    public Task<ActionResult<DeliveryDto>> Failed(Guid id, [FromBody] FailedBody? body, CancellationToken ct) =>
        Change(id, DeliveryAction.Failed, body?.Reason, ct);

    /// <summary>Put a failed delivery back in the queue for another attempt.</summary>
    [HttpPost("{id:guid}/retry")]
    [Authorize(Roles = Dispatchers)]
    public Task<ActionResult<DeliveryDto>> Retry(Guid id, CancellationToken ct) =>
        Change(id, DeliveryAction.Retry, null, ct);

    private async Task<ActionResult<DeliveryDto>> Change(
        Guid id, DeliveryAction action, string? reason, CancellationToken ct)
    {
        // Someone who is only a rider may move their own deliveries along, nobody else's.
        var dispatcher = currentUser.IsInRole(AppRoles.TenantAdmin)
            || currentUser.IsInRole(AppRoles.BranchManager)
            || currentUser.IsInRole(AppRoles.Cashier)
            || currentUser.IsInRole(AppRoles.SuperAdmin);
        return Ok(await mediator.Send(new ChangeDeliveryStatusCommand(id, action, reason, OwnOnly: !dispatcher), ct));
    }
}
