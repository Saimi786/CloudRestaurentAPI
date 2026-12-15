using CloudRestaurent.Modules.Sales.Application.KitchenOrderTickets;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Commands;
using CloudRestaurent.Modules.Sales.Application.Dtos;
using CloudRestaurent.Modules.Sales.Application.Queries;
using CloudRestaurent.Modules.Sales.Domain;
using CloudRestaurent.Infrastructure.Identity;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/orders")]
public sealed class OrdersController(IMediator mediator) : ControllerBase
{
    // Everyone who works the floor, the kitchen or the back office may look at orders.
    // A rider may not: they get their own deliveries from /deliveries/mine and nothing else.
    private const string OrderReaders =
        $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter},{AppRoles.KitchenStaff},{AppRoles.InventoryManager}";

    [HttpGet]
    [Authorize(Roles = OrderReaders)]
    public async Task<ActionResult<IReadOnlyList<OrderSummaryDto>>> List(
        [FromQuery] Guid? branchId = null,
        [FromQuery] OrderStatus? status = null,
        [FromQuery] Guid? customerId = null,
        [FromQuery] int limit = 100,
        CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetOrdersQuery(branchId, status, customerId, limit), ct));

    [HttpGet("{id:guid}")]
    [Authorize(Roles = OrderReaders)]
    public async Task<ActionResult<OrderDto>> Get(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new GetOrderByIdQuery(id), ct));

    [HttpPost]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> Open(
        [FromBody] OpenOrderCommand command, CancellationToken ct)
    {
        var dto = await mediator.Send(command, ct);
        return CreatedAtAction(nameof(Get), new { id = dto.Id }, dto);
    }

    /// <summary>
    /// Send up a sale the till rang while it had no connection. Safe to repeat: the same
    /// clientSaleId always comes back as the same order.
    /// </summary>
    [HttpPost("offline-sync")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<Modules.Sales.Application.Offline.OfflineSaleResultDto>> SyncOffline(
        [FromBody] Modules.Sales.Application.Offline.SyncOfflineSaleCommand command, CancellationToken ct) =>
        Ok(await mediator.Send(command, ct));

    public sealed record AddLineBody(Guid ProductId, decimal Quantity, string? Notes, IReadOnlyList<Guid>? ModifierIds);

    [HttpPost("{id:guid}/lines")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> AddLine(
        Guid id, [FromBody] AddLineBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new AddOrderLineCommand(
            id, body.ProductId, body.Quantity, body.Notes, body.ModifierIds ?? []), ct));

    [HttpDelete("{id:guid}/lines/{lineId:guid}")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> RemoveLine(Guid id, Guid lineId, CancellationToken ct) =>
        Ok(await mediator.Send(new RemoveOrderLineCommand(id, lineId), ct));

    public sealed record SetLineQuantityBody(decimal Quantity);

    /// <summary>
    /// Change a line's quantity in place. Without this the till's only way to correct a
    /// quantity is to delete the line and re-ring it, losing its modifiers.
    /// </summary>
    [HttpPut("{id:guid}/lines/{lineId:guid}/quantity")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> SetLineQuantity(
        Guid id, Guid lineId, [FromBody] SetLineQuantityBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SetOrderLineQuantityCommand(id, lineId, body.Quantity), ct));

    /// <summary>Empty the cart but keep the ticket open (its table and customer stay).</summary>
    [HttpDelete("{id:guid}/lines")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> ClearLines(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new ClearOrderLinesCommand(id), ct));

    public sealed record AddPaymentBody(PaymentMethod Method, decimal Amount, string? Reference);

    [HttpPost("{id:guid}/payments")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier}")]
    public async Task<ActionResult<OrderDto>> AddPayment(
        Guid id, [FromBody] AddPaymentBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new AddPaymentCommand(id, body.Method, body.Amount, body.Reference), ct));

    public sealed record OverrideLinePriceBody(decimal UnitPrice);

    [HttpPut("{id:guid}/lines/{lineId:guid}/price")]
    [HasPermission(AppPermissions.CatalogManagePricing)]
    public async Task<ActionResult<OrderDto>> OverrideLinePrice(
        Guid id, Guid lineId, [FromBody] OverrideLinePriceBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new OverrideLinePriceCommand(id, lineId, body.UnitPrice), ct));

    public sealed record SetCustomerBody(Guid? CustomerId);

    /// <summary>Attach a customer to an open ticket, or clear it back to a walk-in.</summary>
    [HttpPut("{id:guid}/customer")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> SetCustomer(
        Guid id, [FromBody] SetCustomerBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SetOrderCustomerCommand(id, body.CustomerId), ct));

    public sealed record SetDiscountBody(decimal DiscountAmount);

    [HttpPost("{id:guid}/discount")]
    [HasPermission(AppPermissions.SalesApplyDiscount)]
    public async Task<ActionResult<OrderDto>> SetDiscount(
        Guid id, [FromBody] SetDiscountBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SetOrderDiscountCommand(id, body.DiscountAmount), ct));

    public sealed record RedeemPointsBody(int Points);

    [HttpPost("{id:guid}/redeem-points")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier}")]
    public async Task<ActionResult<OrderDto>> RedeemPoints(
        Guid id, [FromBody] RedeemPointsBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SetOrderRewardRedemptionCommand(id, body.Points), ct));

    [HttpGet("{id:guid}/redeem-preview")]
    public async Task<ActionResult<Modules.Sales.Application.Rewards.RewardRedemptionPreviewDto>> RedeemPreview(
        Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new Modules.Sales.Application.Rewards.GetRewardRedemptionPreviewQuery(id), ct));

    public sealed record HoldBody(string? Note);

    /// <summary>
    /// Send to kitchen: returns the items the kitchen has not seen yet, as slips for the
    /// caller to print, and marks them sent. <c>?reprint=true</c> returns the whole order
    /// again without marking anything.
    /// </summary>
    [HttpPost("{id:guid}/kot")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<KotDto>> SendToKitchen(
        Guid id, [FromQuery] bool reprint, CancellationToken ct) =>
        Ok(await mediator.Send(new SendToKitchenCommand(id, reprint), ct));

    /// <summary>Set an open ticket aside at the till, with an optional note to find it by.</summary>
    [HttpPost("{id:guid}/hold")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> Hold(
        Guid id, [FromBody] HoldBody? body, CancellationToken ct) =>
        Ok(await mediator.Send(new HoldOrderCommand(id, body?.Note), ct));

    /// <summary>Bring a held ticket back onto the till.</summary>
    [HttpPost("{id:guid}/resume")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> Resume(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new ResumeOrderCommand(id), ct));

    /// <summary>Staff who can be recorded as having served an order at this branch.</summary>
    [HttpGet("service-staff")]
    public async Task<ActionResult<IReadOnlyList<ServiceStaffDto>>> ServiceStaff(
        [FromQuery] Guid branchId, CancellationToken ct) =>
        Ok(await mediator.Send(new GetServiceStaffQuery(
            branchId, [AppRoles.Waiter, AppRoles.Cashier, AppRoles.BranchManager]), ct));

    public sealed record SetServiceStaffBody(Guid? UserId);

    /// <summary>Record who served an open order, or clear it with a null user.</summary>
    [HttpPut("{id:guid}/service-staff")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> SetServiceStaff(
        Guid id, [FromBody] SetServiceStaffBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SetOrderServiceStaffCommand(id, body.UserId), ct));

    public sealed record SetDeliveryBody(string Address, string? ContactName, string? ContactPhone, string? Notes);

    /// <summary>Record or correct where a delivery order is going.</summary>
    [HttpPut("{id:guid}/delivery")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier},{AppRoles.Waiter}")]
    public async Task<ActionResult<OrderDto>> SetDelivery(
        Guid id, [FromBody] SetDeliveryBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new Modules.Sales.Application.Deliveries.SetOrderDeliveryCommand(
            id, body.Address, body.ContactName, body.ContactPhone, body.Notes), ct));

    [HttpPost("{id:guid}/close")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.Cashier}")]
    public async Task<ActionResult<OrderDto>> Close(
        Guid id, [FromQuery] bool onCredit = false, CancellationToken ct = default) =>
        Ok(await mediator.Send(new CloseOrderCommand(id, onCredit), ct));

    [HttpPost("{id:guid}/void")]
    [Authorize(Roles = $"{AppRoles.TenantAdmin},{AppRoles.BranchManager}")]
    public async Task<ActionResult<OrderDto>> Void(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new VoidOrderCommand(id), ct));
}
