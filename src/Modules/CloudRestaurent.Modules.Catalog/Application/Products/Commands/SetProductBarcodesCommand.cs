using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Catalog.Application.Products.Dtos;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using ProductBarcode = CloudRestaurent.Modules.Catalog.Domain.ProductBarcode;

namespace CloudRestaurent.Modules.Catalog.Application.Products.Commands;

public sealed record BarcodeInput(string Code, bool IsPrimary);

/// <summary>
/// Replaces the full set of barcodes attached to a product. Easier on the
/// client than wiring add/remove/set-primary endpoints — they re-send the
/// final list and the server diffs it.
/// </summary>
public sealed record SetProductBarcodesCommand(
    Guid ProductId,
    IReadOnlyList<BarcodeInput> Barcodes) : IRequest<IReadOnlyList<ProductBarcodeDto>>;

public sealed class SetProductBarcodesValidator : AbstractValidator<SetProductBarcodesCommand>
{
    public SetProductBarcodesValidator()
    {
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.Barcodes).NotNull();

        RuleForEach(x => x.Barcodes).ChildRules(b =>
        {
            b.RuleFor(x => x.Code).NotEmpty().MaximumLength(100);
        });

        // At most one primary — but zero primaries is ok (e.g. all secondary
        // until the user picks one); the handler auto-promotes the first row
        // in that case.
        RuleFor(x => x.Barcodes)
            .Must(list => list.Count(b => b.IsPrimary) <= 1)
            .WithMessage("Only one barcode can be marked primary.")
            .When(x => x.Barcodes is not null);

        // No duplicate codes inside the submitted list — the unique index
        // would catch this server-side, but a clearer field-level error is
        // friendlier.
        RuleFor(x => x.Barcodes)
            .Must(list => list.Select(b => b.Code.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == list.Count)
            .WithMessage("Duplicate barcode entries in the list.")
            .When(x => x.Barcodes is not null);
    }
}

public sealed class SetProductBarcodesHandler(IAppDbContext db, ITenantContext tenant)
    : IRequestHandler<SetProductBarcodesCommand, IReadOnlyList<ProductBarcodeDto>>
{
    public async Task<IReadOnlyList<ProductBarcodeDto>> Handle(
        SetProductBarcodesCommand request, CancellationToken ct)
    {
        var tenantId = tenant.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");

        var product = await db.Set<Product>().FirstOrDefaultAsync(p => p.Id == request.ProductId, ct)
            ?? throw new NotFoundException("Product", request.ProductId);

        // Cross-product collision check: a code can't move from product A to
        // product B inside one tenant. Reject before we touch state.
        var incoming = request.Barcodes.Select(b => b.Code.Trim()).ToList();
        var conflict = await db.Set<ProductBarcode>()
            .Where(b => b.ProductId != product.Id && incoming.Contains(b.Code))
            .Select(b => b.Code)
            .FirstOrDefaultAsync(ct);
        if (conflict is not null)
            throw new ConflictException(
                $"Barcode '{conflict}' is already assigned to another product.");

        var existing = await db.Set<ProductBarcode>()
            .Where(b => b.ProductId == product.Id).ToListAsync(ct);

        db.Set<ProductBarcode>().RemoveRange(existing);

        // No primary explicitly chosen? Promote the first row so receipts /
        // labels always have something to fall back on.
        var anyPrimary = request.Barcodes.Any(b => b.IsPrimary);
        ProductBarcode? primary = null;
        var added = new List<ProductBarcode>();

        for (var i = 0; i < request.Barcodes.Count; i++)
        {
            var input = request.Barcodes[i];
            var isPrimary = input.IsPrimary || (!anyPrimary && i == 0);
            var row = new ProductBarcode(Guid.NewGuid(), tenantId, product.Id, input.Code, isPrimary);
            if (isPrimary) primary = row;
            added.Add(row);
        }
        db.Set<ProductBarcode>().AddRange(added);

        await db.SaveChangesAsync(ct);

        return added
            .OrderByDescending(b => b.IsPrimary)
            .ThenBy(b => b.Code)
            .Select(b => new ProductBarcodeDto(b.Id, b.Code, b.IsPrimary))
            .ToList();
    }
}
