using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Catalog.Application.Recipes.Common;
using CloudRestaurent.Modules.Catalog.Application.Recipes.Dtos;
using CloudRestaurent.Modules.Catalog.Domain.Recipes;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;

namespace CloudRestaurent.Modules.Catalog.Application.Recipes.Queries;

public sealed record GetRecipesQuery(bool IncludeInactive = false)
    : IRequest<IReadOnlyList<RecipeSummaryDto>>;

public sealed class GetRecipesHandler(IAppDbContext db, RecipeCostCalculator costing)
    : IRequestHandler<GetRecipesQuery, IReadOnlyList<RecipeSummaryDto>>
{
    public async Task<IReadOnlyList<RecipeSummaryDto>> Handle(GetRecipesQuery request, CancellationToken ct)
    {
        var recipes = db.Set<Recipe>().AsNoTracking();
        if (!request.IncludeInactive) recipes = recipes.Where(r => r.IsActive);

        var rows = await (
            from r in recipes
            join p in db.Set<Product>().AsNoTracking() on r.ProductId equals p.Id
            orderby p.Name
            select new
            {
                r.Id,
                r.ProductId,
                Sku = p.Sku ?? "",
                p.Name,
                Count = db.Set<RecipeIngredient>().Count(i => i.RecipeId == r.Id),
                r.IsActive,
                Price = p.BasePrice.Amount,
                Currency = p.BasePrice.Currency
            }).ToListAsync(ct);

        // Cost is derived, never stored — one pass over every listed recipe.
        var costs = await costing.ComputeAsync(rows.Select(r => r.Id).ToList(), ct);

        return rows.Select(r =>
        {
            var cost = costs.GetValueOrDefault(r.Id, RecipeCostCalculator.RecipeCost.Empty);
            return new RecipeSummaryDto(
                r.Id, r.ProductId, r.Sku, r.Name, r.Count, r.IsActive,
                cost.CostPerPortion, r.Price, r.Currency, cost.Complete);
        }).ToList();
    }
}
