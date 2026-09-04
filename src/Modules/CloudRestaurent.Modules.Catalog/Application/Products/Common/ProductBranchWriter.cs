using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Catalog.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Catalog.Application.Products.Common;

/// <summary>
/// Writes a product's "available at" set. Shared by create and update so the two can't
/// disagree about what an empty list means.
/// </summary>
public static class ProductBranchWriter
{
    /// <summary>
    /// Replaces the product's branch assignment. Passing <paramref name="availableEverywhere"/>
    /// clears the rows entirely — an unrestricted product carries none.
    /// </summary>
    public static async Task ApplyAsync(
        IAppDbContext db, Product product, Guid tenantId,
        bool availableEverywhere, IReadOnlyList<Guid>? branchIds, CancellationToken ct)
    {
        var existing = await db.Set<ProductBranch>()
            .Where(pb => pb.ProductId == product.Id)
            .ToListAsync(ct);

        if (availableEverywhere)
        {
            product.SetBranchScope(true);
            if (existing.Count > 0) db.Set<ProductBranch>().RemoveRange(existing);
            return;
        }

        var wanted = (branchIds ?? []).Distinct().ToList();
        if (wanted.Count == 0)
            throw new BusinessRuleException(
                "Pick at least one location, or make the product available at all of them.");

        // Every id must be a real branch of this tenant — the global query filter means a
        // foreign branch simply won't be found.
        var valid = await db.Set<Branch>().AsNoTracking()
            .Where(b => wanted.Contains(b.Id))
            .Select(b => b.Id)
            .ToListAsync(ct);
        var unknown = wanted.Except(valid).ToList();
        if (unknown.Count > 0)
            throw new NotFoundException("Branch", unknown[0]);

        product.SetBranchScope(false);

        var toRemove = existing.Where(pb => !valid.Contains(pb.BranchId)).ToList();
        if (toRemove.Count > 0) db.Set<ProductBranch>().RemoveRange(toRemove);

        var have = existing.Select(pb => pb.BranchId).ToHashSet();
        foreach (var branchId in valid.Where(id => !have.Contains(id)))
            db.Set<ProductBranch>().Add(new ProductBranch(Guid.NewGuid(), tenantId, product.Id, branchId));
    }

    /// <summary>Branch ids a product is restricted to; empty when it's sold everywhere.</summary>
    public static async Task<Dictionary<Guid, List<Guid>>> LoadAsync(
        IAppDbContext db, IReadOnlyCollection<Guid> productIds, CancellationToken ct)
    {
        if (productIds.Count == 0) return new Dictionary<Guid, List<Guid>>();
        var rows = await db.Set<ProductBranch>().AsNoTracking()
            .Where(pb => productIds.Contains(pb.ProductId))
            .Select(pb => new { pb.ProductId, pb.BranchId })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.ProductId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.BranchId).ToList());
    }
}
