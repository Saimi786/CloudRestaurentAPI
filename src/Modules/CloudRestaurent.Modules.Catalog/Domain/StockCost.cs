namespace CloudRestaurent.Modules.Catalog.Domain;

/// <summary>
/// What one unit of a product is worth in stock. Every place that values stock uses this, so
/// the stock report, the cost of a sale and the ledger always agree.
/// </summary>
public static class StockCost
{
    /// <summary>
    /// The cost price. An ingredient that is never sold often has only a "price", and that is
    /// what was paid for it. For something sold, the price is what the customer pays, so
    /// without a cost it counts as nothing rather than as no profit.
    /// </summary>
    public static decimal Of(decimal? costPrice, decimal listPrice, bool isSold) =>
        costPrice ?? (isSold ? 0m : listPrice);
}
