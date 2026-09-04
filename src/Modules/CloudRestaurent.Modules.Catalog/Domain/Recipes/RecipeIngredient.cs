using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Catalog.Domain.Recipes;

public class RecipeIngredient : Entity<Guid>
{
    public Guid RecipeId { get; private set; }
    public Guid IngredientProductId { get; private set; }
    public Guid UnitId { get; private set; }
    public decimal Quantity { get; private set; }

    /// <summary>
    /// Prep-loss factor — % of the raw ingredient that survives trim/peel/cook-down
    /// to end up in the finished dish. 100 = no loss (default). 85 = you need to
    /// buy 100/85 ≈ 1.18× the recipe-stated quantity in raw stock for each portion.
    /// Drives the per-order deduction in <c>CloseOrderCommand</c>.
    /// </summary>
    public decimal YieldPercent { get; private set; } = 100m;
    public string? Notes { get; private set; }

    private RecipeIngredient() { }

    public RecipeIngredient(
        Guid id,
        Guid recipeId,
        Guid ingredientProductId,
        Guid unitId,
        decimal quantity,
        string? notes,
        decimal yieldPercent = 100m)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be greater than zero.");
        if (yieldPercent <= 0 || yieldPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(yieldPercent), "Yield % must be in (0, 100].");

        Id = id;
        RecipeId = recipeId;
        IngredientProductId = ingredientProductId;
        UnitId = unitId;
        Quantity = quantity;
        YieldPercent = yieldPercent;
        Notes = notes;
    }
}
