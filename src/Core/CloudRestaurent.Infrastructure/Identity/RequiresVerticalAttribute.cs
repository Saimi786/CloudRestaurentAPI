using CloudRestaurent.Domain.Tenants;
using Microsoft.AspNetCore.Authorization;

namespace CloudRestaurent.Infrastructure.Identity;

/// <summary>
/// Endpoint guard: the signed-in tenant's <see cref="BusinessType"/> must be one of the
/// listed verticals.
///
/// The Angular client already hides restaurant-only screens from a retail tenant, but a
/// hidden button is not a control — the endpoints stayed reachable to anyone who could
/// type a URL or replay a request. This is the same rule enforced where it counts.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequiresVerticalAttribute : AuthorizeAttribute
{
    public const string PolicyPrefix = "vertical:";

    public RequiresVerticalAttribute(params BusinessType[] verticals)
    {
        if (verticals.Length == 0)
            throw new ArgumentException("At least one vertical required.", nameof(verticals));
        Policy = PolicyPrefix + string.Join("|", verticals.Select(v => v.ToString()));
    }
}

public sealed class VerticalRequirement(BusinessType[] verticals) : IAuthorizationRequirement
{
    public IReadOnlyList<BusinessType> Verticals { get; } = verticals;
}
