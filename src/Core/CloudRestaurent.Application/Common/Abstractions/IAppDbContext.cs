using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace CloudRestaurent.Application.Common.Abstractions;

public interface IAppDbContext
{
    DbSet<TEntity> Set<TEntity>() where TEntity : class;
    EntityEntry<TEntity> Entry<TEntity>(TEntity entity) where TEntity : class;
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Wraps several handlers in one atomic unit. Needed where a single user action is
    /// composed of steps that each save — recording a purchase that is received and paid
    /// in one go writes stock, a bill, ledger entries and a payment, and half of that
    /// committed would be worse than none of it.
    ///
    /// Returns null when a transaction is already active, so callers can nest safely:
    /// <c>await using var tx = await db.BeginTransactionAsync(ct);</c> then commit only
    /// when <c>tx is not null</c>.
    /// </summary>
    Task<IDbContextTransaction?> BeginTransactionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Wait until no one else is changing this tenant's books, then hold that until the current
    /// transaction ends. Must be called inside a transaction.
    /// </summary>
    Task LockTenantAsync(Guid tenantId, CancellationToken cancellationToken = default);
}
