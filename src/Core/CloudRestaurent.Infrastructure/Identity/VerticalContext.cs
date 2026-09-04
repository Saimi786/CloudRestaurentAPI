using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace CloudRestaurent.Infrastructure.Identity;

/// <summary>
/// Reads the current tenant's vertical from the database, cached for five minutes.
///
/// Deliberately not a token claim: a claim would let a token minted before a vertical
/// change keep reaching endpoints the tenant no longer has, and correcting it would mean
/// invalidating every issued token. The database stays authoritative, and the cache makes
/// the lookup free in practice.
/// </summary>
public sealed class VerticalContext(
    ITenantContext tenantContext,
    IServiceScopeFactory scopeFactory,
    IMemoryCache cache) : IVerticalContext
{
    internal static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    internal static string CacheKey(Guid tenantId) => $"vertical:{tenantId}";

    public Task<BusinessType?> CurrentAsync(CancellationToken ct = default) =>
        tenantContext.TenantId is { } tenantId
            ? ResolveAsync(scopeFactory, cache, tenantId)
            : Task.FromResult<BusinessType?>(null);

    public async Task<bool> IsAsync(BusinessType vertical, CancellationToken ct = default) =>
        await CurrentAsync(ct) == vertical;

    /// <summary>
    /// Shared with the authorization handler, which runs before any tenant scope exists
    /// and so passes the tenant id straight from the token.
    /// </summary>
    internal static async Task<BusinessType?> ResolveAsync(
        IServiceScopeFactory scopeFactory, IMemoryCache cache, Guid tenantId)
    {
        return await cache.GetOrCreateAsync(CacheKey(tenantId), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheTtl;

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            // IgnoreQueryFilters: Tenant is the subject of the tenant filter, and this can
            // run during authorization, before any tenant scope has been established.
            return await db.Set<Tenant>().AsNoTracking().IgnoreQueryFilters()
                .Where(t => t.Id == tenantId)
                .Select(t => (BusinessType?)t.BusinessType)
                .FirstOrDefaultAsync();
        });
    }
}
