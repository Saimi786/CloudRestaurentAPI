namespace CloudRestaurent.Application.Common.Abstractions;

/// <summary>
/// Resolves the effective unit price for a Product at a Branch at a given time.
/// POS and order-line creation call this. Returns the most-specific active price rule's
/// override, or the Product's BasePrice if no rule applies.
/// </summary>
public interface IPriceResolver
{
    Task<ResolvedPrice> ResolveAsync(
        Guid productId,
        Guid? branchId,
        DateTime atLocal,
        CancellationToken ct,
        // Dine-in 0, takeaway 1, delivery 2. Null = not known; type-specific rules are skipped.
        int? orderType = null);

    /// <summary>
    /// Same rules, resolved for many products at once. The POS needs the effective price
    /// of an entire catalogue to draw its tiles; calling <see cref="ResolveAsync"/> per
    /// product would be one round trip each.
    ///
    /// Only products with a winning rule appear in the result — anything missing is at
    /// its base price.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, ResolvedPrice>> ResolveManyAsync(
        IReadOnlyCollection<Guid> productIds,
        Guid? branchId,
        DateTime atLocal,
        CancellationToken ct,
        int? orderType = null);
}

public sealed record ResolvedPrice(
    decimal Amount,
    string Currency,
    Guid? AppliedRuleId,
    string? AppliedRuleName);
