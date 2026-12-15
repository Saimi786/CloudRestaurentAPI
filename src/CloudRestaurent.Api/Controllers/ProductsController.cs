using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Catalog.Application.Combos;
using CloudRestaurent.Modules.Catalog.Application.ModifierGroups.Dtos;
using CloudRestaurent.Modules.Catalog.Application.Products.Commands;
using CloudRestaurent.Modules.Catalog.Application.Products.Dtos;
using CloudRestaurent.Modules.Catalog.Application.Products.Queries;
using CloudRestaurent.Infrastructure.Identity;
using MediatR;
using CloudRestaurent.Domain.Tenants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;

namespace CloudRestaurent.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/products")]
public sealed class ProductsController(IMediator mediator) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ProductDto>>> List(
        [FromQuery] Guid? categoryId = null,
        [FromQuery] Guid? brandId = null,
        [FromQuery] string? search = null,
        [FromQuery] bool includeInactive = false,
        // The POS passes its branch so tiles show the price that will actually ring up.
        [FromQuery] Guid? branchId = null,
        // ...and its order type, since a rule can price delivery differently from dine-in.
        [FromQuery] int? orderType = null,
        CancellationToken ct = default) =>
        Ok(await mediator.Send(
            new GetProductsQuery(categoryId, brandId, search, includeInactive, branchId, orderType), ct));

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ProductDto>> Get(Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new GetProductByIdQuery(id), ct));

    // POS scan resolver. Returns 404 instead of 200+null so the client can
    // chain on an .error handler instead of inspecting the body.
    [HttpGet("by-barcode")]
    public async Task<ActionResult<ProductDto>> GetByBarcode(
        [FromQuery] string code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
            return BadRequest(new ProblemDetails { Title = "Code is required." });
        var dto = await mediator.Send(new GetProductByBarcodeQuery(code), ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost]
    [Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin}")]
    public async Task<ActionResult<ProductDto>> Create(
        [FromBody] CreateProductCommand command, CancellationToken ct)
    {
        var dto = await mediator.Send(command, ct);
        return CreatedAtAction(nameof(Get), new { id = dto.Id }, dto);
    }

    [HttpPut("{id:guid}")]
    [Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin}")]
    public async Task<ActionResult<ProductDto>> Update(
        Guid id, [FromBody] UpdateProductCommand command, CancellationToken ct)
    {
        if (id != command.Id)
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["id"] = ["Route id and body id must match."]
            });
        return Ok(await mediator.Send(command, ct));
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin}")]
    public async Task<IActionResult> Deactivate(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeactivateProductCommand(id), ct);
        return NoContent();
    }

    /// <summary>Every product's modifier groups at once, for tills that work offline.</summary>
    [HttpGet("modifier-group-map")]
    public async Task<ActionResult<IReadOnlyList<ProductModifierGroupLinkDto>>> GetModifierGroupMap(CancellationToken ct) =>
        Ok(await mediator.Send(new GetProductModifierGroupMapQuery(), ct));

    [HttpGet("{id:guid}/modifier-groups")]
    public async Task<ActionResult<IReadOnlyList<ModifierGroupSummaryDto>>> GetModifierGroups(
        Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new GetProductModifierGroupsQuery(id), ct));

    public sealed record SetModifierGroupsBody(IReadOnlyList<Guid> ModifierGroupIds);

    [HttpPut("{id:guid}/modifier-groups")]
    [Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin}")]
    public async Task<IActionResult> SetModifierGroups(
        Guid id, [FromBody] SetModifierGroupsBody body, CancellationToken ct)
    {
        await mediator.Send(new SetProductModifierGroupsCommand(id, body.ModifierGroupIds ?? []), ct);
        return NoContent();
    }

    public sealed record SetPriceBody(decimal BasePriceAmount, decimal? CostPriceAmount);

    /// <summary>
    /// Reprice a product without reposting the whole record. Used by the recipe screen,
    /// which knows the dish's cost from its ingredients and can set the menu price against it.
    /// </summary>
    [HttpPut("{id:guid}/price")]
    [HasPermission(AppPermissions.CatalogManagePricing)]
    public async Task<IActionResult> SetPrice(
        Guid id, [FromBody] SetPriceBody body, CancellationToken ct)
    {
        await mediator.Send(new SetProductPriceCommand(id, body.BasePriceAmount, body.CostPriceAmount), ct);
        return NoContent();
    }

    public sealed record SetAvailabilityBody(bool IsAvailable);

    [HttpPut("{id:guid}/availability")]
    [HasPermission(AppPermissions.CatalogToggleAvailability)]
    // "86-ing" an item is a kitchen call; retail takes things off sale via stock.
    [RequiresVertical(BusinessType.Restaurant)]
    public async Task<IActionResult> SetAvailability(
        Guid id, [FromBody] SetAvailabilityBody body, CancellationToken ct)
    {
        await mediator.Send(new SetProductAvailabilityCommand(id, body.IsAvailable), ct);
        return NoContent();
    }

    [HttpGet("{id:guid}/availability-windows")]
    [RequiresVertical(BusinessType.Restaurant)]
    public async Task<ActionResult<IReadOnlyList<AvailabilityWindowDto>>> GetWindows(
        Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new GetProductAvailabilityWindowsQuery(id), ct));

    public sealed record SetWindowsBody(IReadOnlyList<AvailabilityWindowInput> Windows);

    [HttpPut("{id:guid}/availability-windows")]
    [HasPermission(AppPermissions.CatalogManageProducts)]
    public async Task<IActionResult> SetWindows(
        Guid id, [FromBody] SetWindowsBody body, CancellationToken ct)
    {
        await mediator.Send(new SetProductAvailabilityWindowsCommand(id, body.Windows ?? []), ct);
        return NoContent();
    }

    public sealed record SetBarcodesBody(IReadOnlyList<BarcodeInput> Barcodes);

    [HttpPut("{id:guid}/barcodes")]
    [Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin}")]
    public async Task<ActionResult<IReadOnlyList<ProductBarcodeDto>>> SetBarcodes(
        Guid id, [FromBody] SetBarcodesBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SetProductBarcodesCommand(id, body.Barcodes ?? []), ct));

    public sealed record ImageUploadResponse(string ImageUrl);

    [HttpPost("{id:guid}/image")]
    [Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin}")]
    [RequestSizeLimit(5 * 1024 * 1024)] // 5 MB cap matches the front-end pre-check.
    public async Task<ActionResult<ImageUploadResponse>> UploadImage(
        Guid id,
        IFormFile file,
        [FromServices] IWebHostEnvironment env,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["file"] = ["A non-empty image file is required."]
            });

        // Whitelist by content-type and extension — never trust either alone.
        var allowed = new Dictionary<string, string>
        {
            ["image/jpeg"] = ".jpg",
            ["image/png"] = ".png",
            ["image/webp"] = ".webp",
            ["image/gif"] = ".gif"
        };
        if (!allowed.TryGetValue(file.ContentType.ToLowerInvariant(), out var ext))
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["file"] = ["Only JPG, PNG, WEBP and GIF images are accepted."]
            });

        // Make sure the product exists (and is in the caller's tenant scope) before
        // we touch disk. Send sets isn't ideal here — go through the existing query.
        var existing = await mediator.Send(new GetProductByIdQuery(id), ct);
        if (existing is null)
            throw new NotFoundException("Product", id);

        var folder = Path.Combine(env.ContentRootPath, "wwwroot", "uploads", "products");
        Directory.CreateDirectory(folder);

        var fileName = $"{id}{ext}";
        var fullPath = Path.Combine(folder, fileName);

        // Wipe any older image at the same id (different extension) so a re-upload
        // doesn't leave orphaned files on disk.
        foreach (var orphan in Directory.EnumerateFiles(folder, $"{id}.*"))
            if (!string.Equals(orphan, fullPath, StringComparison.OrdinalIgnoreCase))
                System.IO.File.Delete(orphan);

        await using (var stream = System.IO.File.Create(fullPath))
            await file.CopyToAsync(stream, ct);

        // Cache-bust by appending the upload tick — the URL changes whenever a
        // fresh image overwrites the same product.
        var url = $"/uploads/products/{fileName}?v={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        // Persist the new URL on the product via the existing update command — keeps
        // tenant scoping + validation centralised.
        await mediator.Send(new SetProductImageUrlCommand(id, url), ct);

        return Ok(new ImageUploadResponse(url));
    }

    [HttpGet("{id:guid}/combo-components")]
    public async Task<ActionResult<IReadOnlyList<ComboComponentDto>>> GetComboComponents(
        Guid id, CancellationToken ct) =>
        Ok(await mediator.Send(new GetComboComponentsQuery(id), ct));

    public sealed record SetComboComponentsBody(IReadOnlyList<ComboInput> Components);

    [HttpPut("{id:guid}/combo-components")]
    [Authorize(Roles = $"{AppRoles.SuperAdmin},{AppRoles.TenantAdmin}")]
    public async Task<ActionResult<IReadOnlyList<ComboComponentDto>>> SetComboComponents(
        Guid id, [FromBody] SetComboComponentsBody body, CancellationToken ct) =>
        Ok(await mediator.Send(new SetComboComponentsCommand(id, body.Components ?? []), ct));
}
