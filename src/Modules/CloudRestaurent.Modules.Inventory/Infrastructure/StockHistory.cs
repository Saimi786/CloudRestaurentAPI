using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Inventory.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Inventory.Infrastructure;

public sealed class StockHistory(IAppDbContext db) : IStockHistory
{
    public Task<bool> HasMovedAsync(Guid productId, CancellationToken ct) =>
        db.Set<StockMovement>().AnyAsync(m => m.ProductId == productId, ct);
}
