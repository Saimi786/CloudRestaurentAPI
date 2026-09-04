using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace CloudRestaurent.Infrastructure.Identity;

/// <summary>
/// Builds a policy on the fly for two prefixes: "perm:" for an OR-list of permissions,
/// and "vertical:" for an OR-list of business types. Both avoid having to register every
/// policy by hand at startup. One provider handles both because ASP.NET Core allows only
/// a single IAuthorizationPolicyProvider.
/// </summary>
public sealed class PermissionPolicyProvider(IOptions<AuthorizationOptions> options)
    : DefaultAuthorizationPolicyProvider(options)
{
    public override async Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (policyName.StartsWith(HasPermissionAttribute.PolicyPrefix, StringComparison.Ordinal))
        {
            var perms = policyName[HasPermissionAttribute.PolicyPrefix.Length..]
                .Split('|', StringSplitOptions.RemoveEmptyEntries);
            return new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(perms))
                .Build();
        }
        if (policyName.StartsWith(RequiresVerticalAttribute.PolicyPrefix, StringComparison.Ordinal))
        {
            var verticals = policyName[RequiresVerticalAttribute.PolicyPrefix.Length..]
                .Split('|', StringSplitOptions.RemoveEmptyEntries)
                .Select(v => Enum.Parse<Domain.Tenants.BusinessType>(v, ignoreCase: true))
                .ToArray();
            return new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .AddRequirements(new VerticalRequirement(verticals))
                .Build();
        }

        return await base.GetPolicyAsync(policyName);
    }
}
