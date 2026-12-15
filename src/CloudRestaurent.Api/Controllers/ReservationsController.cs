using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Modules.Restaurant.Application.Reservations;
using CloudRestaurent.Modules.Restaurant.Domain;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

[ApiController]
[Authorize]
// Bookings are for tables, and only a restaurant has those.
[RequiresVertical(BusinessType.Restaurant)]
[Route("api/v1/reservations")]
public sealed class ReservationsController(IMediator mediator) : ControllerBase
{
    private const string Hosts =
        $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}";

    /// <summary>Bookings at a branch starting in [from, to), earliest first.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ReservationDto>>> List(
        [FromQuery] Guid branchId,
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        [FromQuery] ReservationStatus? status = null,
        CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetReservationsQuery(branchId, from, to, status), ct));

    [HttpPost]
    [Authorize(Roles = Hosts)]
    public async Task<ActionResult<ReservationDto>> Create(
        [FromBody] CreateReservationCommand command, CancellationToken ct) =>
        Ok(await mediator.Send(command, ct));

    public sealed record UpdateBody(
        Guid? TableId, Guid? CustomerId, string GuestName, string? Phone,
        int PartySize, DateTimeOffset ReservedFor, int? DurationMinutes, string? Notes);

    [HttpPut("{id:guid}")]
    [Authorize(Roles = Hosts)]
    public async Task<ActionResult<ReservationDto>> Update(
        Guid id, [FromBody] UpdateBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new UpdateReservationCommand(
            id, body.TableId, body.CustomerId, body.GuestName, body.Phone,
            body.PartySize, body.ReservedFor, body.DurationMinutes, body.Notes), ct));

    [HttpPost("{id:guid}/seat")]
    [Authorize(Roles = Hosts)]
    public Task<ActionResult<ReservationDto>> Seat(Guid id, CancellationToken ct) =>
        Change(id, ReservationAction.Seat, ct);

    [HttpPost("{id:guid}/complete")]
    [Authorize(Roles = Hosts)]
    public Task<ActionResult<ReservationDto>> Complete(Guid id, CancellationToken ct) =>
        Change(id, ReservationAction.Complete, ct);

    [HttpPost("{id:guid}/cancel")]
    [Authorize(Roles = Hosts)]
    public Task<ActionResult<ReservationDto>> Cancel(Guid id, CancellationToken ct) =>
        Change(id, ReservationAction.Cancel, ct);

    [HttpPost("{id:guid}/no-show")]
    [Authorize(Roles = Hosts)]
    public Task<ActionResult<ReservationDto>> NoShow(Guid id, CancellationToken ct) =>
        Change(id, ReservationAction.NoShow, ct);

    private async Task<ActionResult<ReservationDto>> Change(
        Guid id, ReservationAction action, CancellationToken ct) =>
        Ok(await mediator.Send(new ChangeReservationStatusCommand(id, action), ct));
}
