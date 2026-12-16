using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Sales.Domain;

/// <summary>
/// Snapshot of a Modifier applied to an OrderLine. Stores the name and price
/// at order time so historical orders are unaffected by later modifier edits.
/// </summary>
public class OrderLineModifier : Entity<Guid>
{
    public Guid OrderLineId { get; private set; }
    public Guid ModifierId { get; private set; }
    public string Name { get; private set; } = null!;
    public Money PriceAdjustment { get; private set; }

    /// <summary>Stock one portion of this choice uses, as set when it was ordered.</summary>
    public Guid? IngredientProductId { get; private set; }
    public decimal? IngredientQuantity { get; private set; }
    public Guid? IngredientUnitId { get; private set; }

    private OrderLineModifier() { }

    public OrderLineModifier(Guid id, Guid orderLineId, Guid modifierId, string name, Money priceAdjustment,
        Guid? ingredientProductId = null, decimal? ingredientQuantity = null, Guid? ingredientUnitId = null)
    {
        Id = id;
        OrderLineId = orderLineId;
        ModifierId = modifierId;
        Name = name;
        PriceAdjustment = priceAdjustment;
        IngredientProductId = ingredientProductId;
        IngredientQuantity = ingredientQuantity;
        IngredientUnitId = ingredientUnitId;
    }
}
