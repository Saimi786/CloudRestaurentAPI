using CloudRestaurent.Api.Common;
using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Modules.Sales.Application.OnlineOrdering;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Api.Controllers;

/// <summary>
/// The only endpoints a guest reaches without signing in: the menu behind a QR code, and
/// sending an order from it. The tenant comes from the branch id in the link — never from
/// anything else the caller sends — and is pinned for the rest of the request so the
/// ordinary tenant filter keeps every query inside that one business.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/v1/public")]
[EnableRateLimiting(PublicRateLimits.Read)]
public sealed class PublicMenuController(IMediator mediator, IAppDbContext db) : ControllerBase
{
    [HttpGet("menu/{branchId:guid}")]
    public async Task<ActionResult<PublicMenuDto>> Menu(
        Guid branchId, [FromQuery] string? table, CancellationToken ct)
    {
        await PinTenantAsync(branchId, ct);
        return Ok(await mediator.Send(new GetPublicMenuQuery(branchId, table), ct));
    }

    public sealed record OrderBody(
        string? TableCode, OrderType Type, string GuestName, string? Phone, string? Address, string? Notes,
        IReadOnlyList<GuestOrderLineInput> Lines);

    [HttpPost("menu/{branchId:guid}/orders")]
    [EnableRateLimiting(PublicRateLimits.Write)]
    [RequestSizeLimit(32 * 1024)]
    public async Task<ActionResult<OnlineOrderReceiptDto>> Order(
        Guid branchId, [FromBody] OrderBody body, CancellationToken ct)
    {
        await PinTenantAsync(branchId, ct);
        return Ok(await mediator.Send(new SubmitOnlineOrderCommand(
            branchId, body.TableCode, body.Type, body.GuestName, body.Phone, body.Address, body.Notes,
            body.Lines ?? []), ct));
    }

    /// <summary>Lets the guest's page show "accepted" or "declined". Needs both ids from their own order.</summary>
    [HttpGet("menu/{branchId:guid}/orders/{id:guid}")]
    public async Task<ActionResult<OnlineOrderReceiptDto>> OrderStatus(Guid branchId, Guid id, CancellationToken ct)
    {
        await PinTenantAsync(branchId, ct);
        return Ok(await mediator.Send(new GetOnlineOrderReceiptQuery(id), ct));
    }

    private async Task PinTenantAsync(Guid branchId, CancellationToken ct)
    {
        // The one unfiltered read: which business owns this branch. Only an active branch
        // of an active restaurant tenant has a public menu.
        var tenantId = await (
            from b in db.Set<Branch>().IgnoreQueryFilters().AsNoTracking()
            join t in db.Set<Tenant>().IgnoreQueryFilters().AsNoTracking() on b.TenantId equals t.Id
            where b.Id == branchId && b.IsActive && t.IsActive && t.BusinessType == BusinessType.Restaurant
            select (Guid?)t.Id).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Menu", branchId);

        HttpContext.Items[TenantContext.PublicTenantKey] = tenantId;
    }
}
