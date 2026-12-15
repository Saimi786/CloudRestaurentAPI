using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;

namespace CloudRestaurent.Infrastructure.Identity;

/// <summary>
/// Gives a SuperAdmin principal every other application role.
///
/// SuperAdmin sits at the top of the role hierarchy, and
/// <see cref="PermissionAuthorizationHandler"/> already short-circuits every permission
/// check for it. Plain <c>[Authorize(Roles = …)]</c> attributes are string matches
/// though, so a SuperAdmin was refused by any endpoint whose list happened not to name
/// it — which was most of them, including every write endpoint on the POS. Expanding the
/// roles here makes both styles of check agree instead of relying on ~40 attribute lists
/// each remembering to spell SuperAdmin out.
///
/// This does not widen what a SuperAdmin can reach: tenant isolation is enforced by the
/// EF global query filters against the token's tenant, not by these role lists.
/// </summary>
public sealed class SuperAdminRoleExpansion : IClaimsTransformation
{
    public const string ExpansionIssuer = "role-expansion";

    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
            return Task.FromResult(principal);

        if (principal.Identity is not ClaimsIdentity identity)
            return Task.FromResult(principal);

        // JWTs here use the short "role" claim (MapInboundClaims is off); check both so
        // this keeps working if the token shape ever changes.
        var roles = principal.FindAll(identity.RoleClaimType).Select(c => c.Value)
            .Concat(principal.FindAll(ClaimTypes.Role).Select(c => c.Value))
            .Concat(principal.FindAll("role").Select(c => c.Value))
            .ToHashSet(StringComparer.Ordinal);

        if (!roles.Contains(AppRoles.SuperAdmin))
            return Task.FromResult(principal);

        foreach (var role in AppRoles.All)
        {
            // Guard against re-adding: the transformation can run more than once per
            // principal in some pipelines.
            if (roles.Contains(role)) continue;
            // Stamped with its own issuer so token renewal can tell granted-for-this-request
            // roles from the ones the token really carries.
            identity.AddClaim(new Claim(identity.RoleClaimType, role, ClaimValueTypes.String, ExpansionIssuer));
        }

        return Task.FromResult(principal);
    }
}
