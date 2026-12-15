using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Modules.Accounting.Application.Reports;
using CloudRestaurent.Modules.Inventory.Application.Queries;
using CloudRestaurent.Modules.Sales.Application.Reports;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

[ApiController]
[Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin},{AppRoles.BranchManager}")]
[Route("api/v1/reports")]
public sealed class ReportsController(IMediator mediator) : ControllerBase
{
    [HttpGet("sales-summary")]
    public async Task<ActionResult<SalesSummaryDto>> SalesSummary(
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        [FromQuery] Guid? branchId,
        CancellationToken ct,
        [FromQuery] int utcOffsetMinutes = 0) =>
        Ok(await mediator.Send(new GetSalesSummaryQuery(from, to, branchId, utcOffsetMinutes), ct));

    [HttpGet("top-products")]
    public async Task<ActionResult<IReadOnlyList<TopProductRow>>> TopProducts(
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        [FromQuery] Guid? branchId,
        [FromQuery] int take = 20,
        CancellationToken ct = default) =>
        Ok(await mediator.Send(new GetTopProductsQuery(from, to, branchId, take), ct));

    /// <summary>Closed sales grouped by the member of staff who served them.</summary>
    [HttpGet("service-staff")]
    public async Task<ActionResult<IReadOnlyList<ServiceStaffRow>>> ServiceStaff(
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        [FromQuery] Guid? branchId,
        CancellationToken ct) =>
        Ok(await mediator.Send(new GetServiceStaffReportQuery(from, to, branchId), ct));

    /// <summary>Closed dine-in sales grouped by table.</summary>
    [HttpGet("sales-by-table")]
    [RequiresVertical(CloudRestaurent.Domain.Tenants.BusinessType.Restaurant)]
    public async Task<ActionResult<IReadOnlyList<SalesByTableRow>>> SalesByTable(
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        [FromQuery] Guid? branchId,
        CancellationToken ct) =>
        Ok(await mediator.Send(new GetSalesByTableQuery(from, to, branchId), ct));

    /// <summary>Every item sold, placed by popularity and margin: star, plowhorse, puzzle, dog.</summary>
    [HttpGet("menu-engineering")]
    public async Task<ActionResult<MenuEngineeringDto>> MenuEngineering(
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        [FromQuery] Guid? branchId,
        CancellationToken ct) =>
        Ok(await mediator.Send(new GetMenuEngineeringQuery(from, to, branchId), ct));

    [Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin},{AppRoles.BranchManager},{AppRoles.InventoryManager}")]
    [HttpGet("stock-valuation")]
    public async Task<ActionResult<StockValuationDto>> StockValuation(
        [FromQuery] Guid? branchId, CancellationToken ct) =>
        Ok(await mediator.Send(new GetStockValuationQuery(branchId), ct));

    [HttpGet("profit-and-loss")]
    public async Task<ActionResult<ProfitAndLossDto>> ProfitAndLoss(
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        CancellationToken ct) =>
        Ok(await mediator.Send(new GetProfitAndLossQuery(from, to), ct));

    [HttpGet("tax-summary")]
    public async Task<ActionResult<TaxSummaryDto>> TaxSummary(
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        [FromQuery] Guid? branchId,
        CancellationToken ct) =>
        Ok(await mediator.Send(new GetTaxSummaryQuery(from, to, branchId), ct));

    [HttpGet("expense-by-category")]
    public async Task<ActionResult<ExpenseByCategoryDto>> ExpenseByCategory(
        [FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to,
        [FromQuery] Guid? branchId,
        CancellationToken ct) =>
        Ok(await mediator.Send(new GetExpenseByCategoryQuery(from, to, branchId), ct));
}
