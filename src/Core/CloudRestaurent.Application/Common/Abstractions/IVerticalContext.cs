using CloudRestaurent.Domain.Tenants;

namespace CloudRestaurent.Application.Common.Abstractions;

/// <summary>
/// What kind of business is signed in. Endpoint-level guards cover whole features, but
/// some vertical rules live inside a request rather than on a route — a dine-in ticket is
/// an order attribute, not its own endpoint — so handlers need to ask the same question.
/// </summary>
public interface IVerticalContext
{
    /// <summary>
    /// The current tenant's vertical, or null for a platform-level caller with no tenant.
    /// Cached briefly: a tenant's vertical changes approximately never.
    /// </summary>
    Task<BusinessType?> CurrentAsync(CancellationToken ct = default);

    /// <summary>True when the current tenant is one of the given verticals.</summary>
    Task<bool> IsAsync(BusinessType vertical, CancellationToken ct = default);
}
