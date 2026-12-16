namespace CloudRestaurent.Application.Common.Abstractions;

/// <summary>Lets the catalogue ask about stock without depending on the Inventory module.</summary>
public interface IStockHistory
{
    /// <summary>True once any stock of this product has moved.</summary>
    Task<bool> HasMovedAsync(Guid productId, CancellationToken ct);
}

/// <summary>Cash leaving or entering the drawer of whoever is at the till.</summary>
public interface ICashDrawer
{
    /// <summary>
    /// Take money out of the user's open drawer, if they have one. Adds to the context; the
    /// caller saves.
    /// </summary>
    Task PayOutAsync(Guid userId, decimal amount, Guid sourceId, string? reference, string? note, CancellationToken ct);
}
