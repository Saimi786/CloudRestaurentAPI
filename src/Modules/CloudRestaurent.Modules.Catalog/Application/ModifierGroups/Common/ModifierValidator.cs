using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Catalog.Application.ModifierGroups.Dtos;
using CloudRestaurent.Modules.Catalog.Domain.Modifiers;
using CloudRestaurent.Domain.Common;
using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Catalog.Application.ModifierGroups.Common;

internal static class ModifierValidator
{
    public static async Task<List<Modifier>> ValidateAndBuildAsync(
        IAppDbContext db,
        Guid modifierGroupId,
        IReadOnlyList<ModifierInput> inputs,
        CancellationToken ct)
    {
        if (inputs.Count == 0)
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["modifiers"] = ["A modifier group must have at least one modifier."]
            });

        var duplicateNames = inputs
            .GroupBy(m => m.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicateNames.Count > 0)
            throw new ValidationException(new Dictionary<string, string[]>
            {
                ["modifiers"] = [$"Duplicate modifier name(s): {string.Join(", ", duplicateNames)}."]
            });

        foreach (var i in inputs.Where(i => i.IngredientProductId is not null))
        {
            string? problem = null;
            var product = await db.Set<Product>().AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == i.IngredientProductId, ct);
            if (product is null) problem = "the stock item no longer exists";
            else if (!product.IsStockTracked) problem = $"'{product.Name}' is not stock-tracked";
            else if (i.IngredientQuantity is null or 0m || i.IngredientUnitId is null) problem = "enter how much of it is used, and the unit";
            else
            {
                var unitIds = new[] { i.IngredientUnitId.Value, product.UnitId }.Distinct().ToList();
                var groups = await db.Set<Unit>().AsNoTracking().Where(u => unitIds.Contains(u.Id))
                    .Select(u => new { u.Id, u.GroupId }).ToListAsync(ct);
                if (groups.Count != unitIds.Count || groups.Select(g => g.GroupId).Distinct().Count() != 1)
                    problem = $"that unit can't be converted to the one '{product.Name}' is kept in";
            }
            if (problem is not null)
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    ["modifiers"] = [$"{i.Name.Trim()}: {problem}."]
                });
        }

        return inputs.Select(i => new Modifier(
            Guid.NewGuid(),
            modifierGroupId,
            i.Name.Trim(),
            new Money(i.PriceAdjustmentAmount, i.PriceAdjustmentCurrency.ToUpperInvariant()),
            i.DisplayOrder,
            i.IsDefault,
            i.IngredientProductId, i.IngredientQuantity, i.IngredientUnitId)
        ).ToList();
    }
}
