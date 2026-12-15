using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Catalog.Domain.Modifiers;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Catalog.Application.Products.Queries;

public sealed record ProductModifierGroupLinkDto(Guid ProductId, Guid ModifierGroupId, int DisplayOrder);

/// <summary>
/// Which modifier groups every product offers, in one answer. A till keeps this on the
/// device so it can still ask "extra cheese?" when the server can't be reached; asking
/// product by product would mean one request per menu item.
/// </summary>
public sealed record GetProductModifierGroupMapQuery : IRequest<IReadOnlyList<ProductModifierGroupLinkDto>>;

public sealed class GetProductModifierGroupMapHandler(IAppDbContext db)
    : IRequestHandler<GetProductModifierGroupMapQuery, IReadOnlyList<ProductModifierGroupLinkDto>>
{
    public async Task<IReadOnlyList<ProductModifierGroupLinkDto>> Handle(GetProductModifierGroupMapQuery request, CancellationToken ct) =>
        await (
            from link in db.Set<ProductModifierGroup>().AsNoTracking()
            join g in db.Set<ModifierGroup>().AsNoTracking() on link.ModifierGroupId equals g.Id
            orderby link.ProductId, link.DisplayOrder, g.Name
            select new ProductModifierGroupLinkDto(link.ProductId, link.ModifierGroupId, link.DisplayOrder)
        ).ToListAsync(ct);
}
