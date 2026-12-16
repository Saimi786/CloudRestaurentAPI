using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Common;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;

namespace CloudRestaurent.Modules.Catalog.Application.Products.Commands;

/// <summary>
/// Narrow update of selling price and (optionally) cost price. Exists so the recipe
/// screen can reprice a dish from its costing without reposting the whole product —
/// the same reason SetProductImageUrlCommand exists.
///
/// <paramref name="CostPriceAmount"/> is what the recipe says one portion costs; the
/// recipe screen sends it when the user asks to store the calculated figure, which is
/// what stock valuation and margin reports then read.
/// </summary>
public sealed record SetProductPriceCommand(
    Guid Id,
    decimal BasePriceAmount,
    decimal? CostPriceAmount) : IRequest<Unit>, IExclusiveCommand;

public sealed class SetProductPriceValidator : AbstractValidator<SetProductPriceCommand>
{
    public SetProductPriceValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.BasePriceAmount).GreaterThanOrEqualTo(0);
        RuleFor(x => x.CostPriceAmount).GreaterThanOrEqualTo(0)
            .When(x => x.CostPriceAmount.HasValue);
    }
}

public sealed class SetProductPriceHandler(IAppDbContext db, ILedgerPoster ledger)
    : IRequestHandler<SetProductPriceCommand, Unit>
{
    public async Task<Unit> Handle(SetProductPriceCommand request, CancellationToken ct)
    {
        var product = await db.Set<Product>().FirstOrDefaultAsync(p => p.Id == request.Id, ct)
            ?? throw new NotFoundException("Product", request.Id);

        var entry = db.Entry(product);
        decimal Cost() => Domain.StockCost.Of(
            (decimal?)entry.Property("CostPriceAmount").CurrentValue, product.BasePrice.Amount, product.IsSold);
        var oldCost = Cost();

        product.SetBasePrice(request.BasePriceAmount);

        if (request.CostPriceAmount is { } cost)
        {
            // CostPrice is Ignore()d on the entity — the real values are shadow columns.
            product.SetCostPrice(new Money(cost, product.BasePrice.Currency));
            entry.Property("CostPriceAmount").CurrentValue = cost;
            entry.Property("CostPriceCurrency").CurrentValue = product.BasePrice.Currency;
        }

        await db.SaveChangesAsync(ct);
        await ledger.PostCostChangeAsync(product.TenantId, product.Id, oldCost, Cost(), ct);
        return Unit.Value;
    }
}
