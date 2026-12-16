using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Catalog.Domain.Modifiers;

public class Modifier : Entity<Guid>
{
    public Guid ModifierGroupId { get; private set; }
    public string Name { get; private set; } = null!;

    /// <summary>How much this modifier adds (or subtracts) from the order line.</summary>
    public Money PriceAdjustment { get; private set; }

    public int DisplayOrder { get; private set; }
    public bool IsDefault { get; private set; }

    /// <summary>
    /// What choosing this takes off the shelf, if anything: 30 g of cheese for "extra cheese".
    /// Negative for a choice that leaves something out of the recipe ("no cheese").
    /// </summary>
    public Guid? IngredientProductId { get; private set; }
    public decimal? IngredientQuantity { get; private set; }
    public Guid? IngredientUnitId { get; private set; }

    private Modifier() { }

    public Modifier(
        Guid id,
        Guid modifierGroupId,
        string name,
        Money priceAdjustment,
        int displayOrder,
        bool isDefault,
        Guid? ingredientProductId = null,
        decimal? ingredientQuantity = null,
        Guid? ingredientUnitId = null)
    {
        Id = id;
        ModifierGroupId = modifierGroupId;
        Name = name;
        PriceAdjustment = priceAdjustment;
        DisplayOrder = displayOrder;
        IsDefault = isDefault;
        if (ingredientProductId is not null && ingredientQuantity is not (null or 0m) && ingredientUnitId is not null)
        {
            IngredientProductId = ingredientProductId;
            IngredientQuantity = ingredientQuantity;
            IngredientUnitId = ingredientUnitId;
        }
    }
}
