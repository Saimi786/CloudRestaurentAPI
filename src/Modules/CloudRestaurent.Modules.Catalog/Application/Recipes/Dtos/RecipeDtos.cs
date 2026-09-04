namespace CloudRestaurent.Modules.Catalog.Application.Recipes.Dtos;

public sealed record RecipeIngredientDto(
    Guid Id,
    Guid IngredientProductId,
    string IngredientProductSku,
    string IngredientProductName,
    Guid UnitId,
    string UnitCode,
    decimal Quantity,
    decimal YieldPercent,
    string? Notes,
    // Costing — recomputed on every read from the ingredient's current price,
    // so a repriced ingredient shows up here immediately.
    decimal QuantityPerPortion,
    string ProductUnitCode,
    decimal UnitCost,
    decimal LineCost,
    bool PriceMissing);

public sealed record RecipeStepDto(
    Guid Id,
    int StepNumber,
    string Instruction,
    int? DurationMinutes);

public sealed record RecipeStepInput(
    int StepNumber,
    string Instruction,
    int? DurationMinutes);

public sealed record RecipeDto(
    Guid Id,
    Guid ProductId,
    string ProductSku,
    string ProductName,
    string? Notes,
    decimal BatchYield,
    bool IsActive,
    IReadOnlyList<RecipeIngredientDto> Ingredients,
    IReadOnlyList<RecipeStepDto> Steps,
    // What one portion costs to make, and what it currently sells for.
    decimal CostPerPortion,
    decimal SellingPrice,
    string Currency,
    /// <summary>False when an ingredient has no price, so the cost is understated.</summary>
    bool CostComplete);

public sealed record RecipeSummaryDto(
    Guid Id,
    Guid ProductId,
    string ProductSku,
    string ProductName,
    int IngredientCount,
    bool IsActive,
    decimal CostPerPortion,
    decimal SellingPrice,
    string Currency,
    bool CostComplete);

public sealed record RecipeIngredientInput(
    Guid IngredientProductId,
    Guid UnitId,
    decimal Quantity,
    string? Notes,
    decimal YieldPercent = 100m);
