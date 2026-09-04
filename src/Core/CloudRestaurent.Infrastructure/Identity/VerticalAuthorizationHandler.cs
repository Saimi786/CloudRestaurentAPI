using CloudRestaurent.Domain.Tenants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace CloudRestaurent.Infrastructure.Identity;

/// <summary>
/// Checks the signed-in tenant's vertical against the endpoint's requirement. The lookup
/// itself lives in <see cref="VerticalContext"/> and is shared with the handlers that need
/// the same answer mid-request.
/// </summary>
public sealed class VerticalAuthorizationHandler(
    IServiceScopeFactory scopeFactory,
    IMemoryCache cache)
    : AuthorizationHandler<VerticalRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, VerticalRequirement requirement)
    {
        var raw = context.User.FindFirst("tid")?.Value;
        if (!Guid.TryParse(raw, out var tenantId))
        {
            // No tenant on the token: a platform-level caller, not a tenant operator.
            // SuperAdmin supports every vertical; anyone else simply has no vertical and
            // therefore no claim to a vertical-specific endpoint.
            if (context.User.IsInRole(AppRoles.SuperAdmin))
                context.Succeed(requirement);
            return;
        }

        var businessType = await VerticalContext.ResolveAsync(scopeFactory, cache, tenantId);

        if (businessType is { } vertical && requirement.Verticals.Contains(vertical))
            context.Succeed(requirement);
    }
}
