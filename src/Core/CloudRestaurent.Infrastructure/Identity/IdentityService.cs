using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Infrastructure.Identity;

public sealed class IdentityService(UserManager<AppUser> userManager, AppDbContext db) : IIdentityService
{
    public async Task<AuthenticatedUser?> ValidateCredentialsAsync(string email, string password, CancellationToken ct)
    {
        var user = await userManager.FindByEmailAsync(email);
        if (user is null || !user.IsActive) return null;
        if (!await userManager.CheckPasswordAsync(user, password)) return null;

        var roles = await userManager.GetRolesAsync(user);
        var branchIds = await LoadBranchIdsAsync(user.Id, ct);

        user.LastLoginAt = DateTimeOffset.UtcNow;
        await userManager.UpdateAsync(user);

        return new AuthenticatedUser(
            user.Id, user.Email!, user.FullName, user.TenantId,
            roles.ToList(), branchIds, user.MaxDiscountPercent);
    }

    public async Task<bool> IsUserActiveAsync(Guid userId, CancellationToken ct)
    {
        var user = await db.Set<AppUser>().AsNoTracking().IgnoreQueryFilters()
            .Where(u => u.Id == userId).Select(u => new { u.IsActive, u.TenantId }).FirstOrDefaultAsync(ct);
        return user is { IsActive: true } && await IsTenantActiveAsync(user.TenantId, ct);
    }

    public Task<bool> IsTenantActiveAsync(Guid tenantId, CancellationToken ct) =>
        db.Set<CloudRestaurent.Domain.Tenants.Tenant>().AsNoTracking().IgnoreQueryFilters()
            .AnyAsync(t => t.Id == tenantId && t.IsActive, ct);

    public async Task<IReadOnlyList<UserSummary>> ListUsersAsync(Guid tenantId, bool includeInactive, CancellationToken ct)
    {
        var query = userManager.Users.Where(u => u.TenantId == tenantId);
        if (!includeInactive) query = query.Where(u => u.IsActive);

        var users = await query.OrderBy(u => u.Email).ToListAsync(ct);
        var userIds = users.Select(u => u.Id).ToList();

        // Single round-trip for everyone's branch assignments rather than N+1.
        var branchMap = await db.UserBranches.AsNoTracking()
            .Where(ub => userIds.Contains(ub.UserId))
            .GroupBy(ub => ub.UserId)
            .ToDictionaryAsync(g => g.Key, g => g.Select(x => x.BranchId).ToList(), ct);

        var result = new List<UserSummary>(users.Count);
        foreach (var u in users)
        {
            var roles = await userManager.GetRolesAsync(u);
            var branchIds = branchMap.TryGetValue(u.Id, out var list) ? (IReadOnlyList<Guid>)list : Array.Empty<Guid>();
            result.Add(ToSummary(u, roles, branchIds));
        }
        return result;
    }

    public async Task<UserSummary?> GetUserAsync(Guid id, Guid tenantId, CancellationToken ct)
    {
        var user = await userManager.Users.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId, ct);
        if (user is null) return null;
        var roles = await userManager.GetRolesAsync(user);
        var branchIds = await LoadBranchIdsAsync(user.Id, ct);
        return ToSummary(user, roles, branchIds);
    }

    public async Task<UserSummary> CreateUserAsync(CreateUserInput input, CancellationToken ct)
    {
        // Validate roles BEFORE creating the user — otherwise an invalid role
        // leaves an orphan account in the DB after the role-assignment throws.
        var validatedRoles = input.Roles.Count > 0
            ? ValidateRoles(input.Roles)
            : Array.Empty<string>();

        if (await userManager.FindByEmailAsync(input.Email) is not null)
            throw new IdentityOperationException(
                $"A user with email '{input.Email}' already exists.");

        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            UserName = input.Email,
            Email = input.Email,
            EmailConfirmed = true,
            FullName = input.FullName,
            TenantId = input.TenantId,
            IsActive = true,
            MaxDiscountPercent = input.MaxDiscountPercent
        };

        var create = await userManager.CreateAsync(user, input.Password);
        if (!create.Succeeded) throw FromIdentityResult(create);

        if (validatedRoles.Length > 0)
        {
            var add = await userManager.AddToRolesAsync(user, validatedRoles);
            if (!add.Succeeded) throw FromIdentityResult(add);
        }

        if (input.BranchIds.Count > 0)
            await SetBranchAssignmentsAsync(user.Id, input.TenantId, input.BranchIds, ct);

        var assignedRoles = await userManager.GetRolesAsync(user);
        var branchIds = await LoadBranchIdsAsync(user.Id, ct);
        return ToSummary(user, assignedRoles, branchIds);
    }

    public async Task<UserSummary> UpdateUserAsync(
        Guid id, Guid tenantId, UpdateUserInput input, CancellationToken ct)
    {
        var user = await userManager.Users.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId, ct)
            ?? throw new IdentityOperationException("User not found in this tenant.");

        user.FullName = input.FullName;
        user.IsActive = input.IsActive;
        user.MaxDiscountPercent = input.MaxDiscountPercent;
        var update = await userManager.UpdateAsync(user);
        if (!update.Succeeded) throw FromIdentityResult(update);

        var current = await userManager.GetRolesAsync(user);
        var desired = ValidateRoles(input.Roles);

        var toRemove = current.Except(desired).ToList();
        var toAdd = desired.Except(current).ToList();

        if (toRemove.Count > 0)
        {
            var r = await userManager.RemoveFromRolesAsync(user, toRemove);
            if (!r.Succeeded) throw FromIdentityResult(r);
        }
        if (toAdd.Count > 0)
        {
            var a = await userManager.AddToRolesAsync(user, toAdd);
            if (!a.Succeeded) throw FromIdentityResult(a);
        }

        await SetBranchAssignmentsAsync(user.Id, tenantId, input.BranchIds, ct);

        var finalRoles = await userManager.GetRolesAsync(user);
        var branchIds = await LoadBranchIdsAsync(user.Id, ct);
        return ToSummary(user, finalRoles, branchIds);
    }

    public async Task ResetPasswordAsync(Guid id, Guid tenantId, string newPassword, CancellationToken ct)
    {
        var user = await userManager.Users.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId, ct)
            ?? throw new IdentityOperationException("User not found in this tenant.");

        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        var result = await userManager.ResetPasswordAsync(user, token, newPassword);
        if (!result.Succeeded) throw FromIdentityResult(result);
    }

    public async Task DeactivateUserAsync(Guid id, Guid tenantId, CancellationToken ct)
    {
        var user = await userManager.Users.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId, ct)
            ?? throw new IdentityOperationException("User not found in this tenant.");

        if (!user.IsActive) return;
        user.IsActive = false;
        var result = await userManager.UpdateAsync(user);
        if (!result.Succeeded) throw FromIdentityResult(result);
    }

    public async Task SetBranchAssignmentsAsync(
        Guid userId, Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct)
    {
        var existing = await db.UserBranches
            .Where(ub => ub.UserId == userId)
            .ToListAsync(ct);
        var desired = branchIds.Distinct().ToHashSet();

        // Remove rows no longer wanted.
        var toRemove = existing.Where(ub => !desired.Contains(ub.BranchId)).ToList();
        if (toRemove.Count > 0) db.UserBranches.RemoveRange(toRemove);

        // Add new rows.
        var current = existing.Select(ub => ub.BranchId).ToHashSet();
        foreach (var bid in desired.Where(b => !current.Contains(b)))
        {
            db.UserBranches.Add(new UserBranch
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = userId,
                BranchId = bid
            });
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<UserSummary>> ListUsersByBranchAsync(
        Guid branchId, CancellationToken ct)
    {
        // Cross-tenant: SuperAdmin needs to see every user assigned to this branch
        // regardless of which tenant they belong to. UserBranches isn't ITenantScoped
        // for the purposes of this query — we filter by BranchId directly.
        var userIds = await db.UserBranches.AsNoTracking()
            .Where(ub => ub.BranchId == branchId)
            .Select(ub => ub.UserId)
            .ToListAsync(ct);

        if (userIds.Count == 0) return Array.Empty<UserSummary>();

        var users = await userManager.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .OrderBy(u => u.Email)
            .ToListAsync(ct);

        // Same single-query-per-user trade-off as ListUsersAsync; ASP.NET Identity
        // doesn't expose a bulk role-fetch API.
        var summaries = new List<UserSummary>(users.Count);
        foreach (var u in users)
        {
            var roles = await userManager.GetRolesAsync(u);
            var branchIds = await db.UserBranches.AsNoTracking()
                .Where(ub => ub.UserId == u.Id)
                .Select(ub => ub.BranchId)
                .ToListAsync(ct);
            summaries.Add(ToSummary(u, roles, branchIds));
        }
        return summaries;
    }

    public async Task ResetPasswordCrossTenantAsync(Guid userId, string newPassword, CancellationToken ct)
    {
        var user = await userManager.Users.FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new IdentityOperationException("User not found.");

        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        var result = await userManager.ResetPasswordAsync(user, token, newPassword);
        if (!result.Succeeded) throw FromIdentityResult(result);
    }

    public async Task<LocationUsersResult> ProvisionLocationUsersAsync(
        ProvisionLocationUsersInput input, CancellationToken ct)
    {
        // --- 1) Platform support account (ours) -----------------------------------
        var (supportId, supportEmail, supportPassword) = await EnsureLocationSupportUserAsync(
            input.TenantId, input.TenantSlug, input.BranchId, input.BranchName, input.BranchCode, ct);

        // --- 2) Store admin (the customer's person) -------------------------------
        var adminEmail = input.AdminEmail.Trim();
        var admin = await userManager.FindByEmailAsync(adminEmail);
        if (admin is not null)
            throw new IdentityOperationException($"A user with email '{adminEmail}' already exists.");

        admin = new AppUser
        {
            Id = Guid.NewGuid(),
            UserName = adminEmail,
            Email = adminEmail,
            EmailConfirmed = true,
            FullName = input.AdminFullName.Trim(),
            TenantId = input.TenantId,
            IsActive = true
        };

        var adminCreated = await userManager.CreateAsync(admin, input.AdminPassword);
        if (!adminCreated.Succeeded)
        {
            // Don't strand a support account for a location whose admin never materialised —
            // but only clean up the one we created in this call.
            if (supportPassword is not null) await DeleteUserAsync(supportId);
            throw FromIdentityResult(adminCreated);
        }

        var adminRole = await userManager.AddToRoleAsync(admin, AppRoles.BranchManager);
        if (!adminRole.Succeeded)
        {
            await userManager.DeleteAsync(admin);
            if (supportPassword is not null) await DeleteUserAsync(supportId);
            throw FromIdentityResult(adminRole);
        }

        // --- 3) Scope the admin to the location (support was scoped in step 1) -----
        await AssignBranchAsync(admin.Id, input.TenantId, input.BranchId, ct);

        return new LocationUsersResult(
            supportId, supportEmail, supportPassword, admin.Id, adminEmail);
    }

    public async Task<(Guid UserId, string Email, string? Password)> EnsureLocationSupportUserAsync(
        Guid tenantId, string tenantSlug, Guid branchId, string branchName, string branchCode,
        CancellationToken ct)
    {
        var email = IIdentityService.SupportEmailFor(tenantSlug, branchCode);
        string? password = null;

        var support = await userManager.FindByEmailAsync(email);
        if (support is null)
        {
            password = GeneratePassword();
            support = new AppUser
            {
                Id = Guid.NewGuid(),
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FullName = $"Platform Support — {branchName}",
                TenantId = tenantId,
                IsActive = true
            };

            var created = await userManager.CreateAsync(support, password);
            if (!created.Succeeded) throw FromIdentityResult(created);

            var role = await userManager.AddToRoleAsync(support, AppRoles.TenantAdmin);
            if (!role.Succeeded)
            {
                await userManager.DeleteAsync(support);
                throw FromIdentityResult(role);
            }
        }

        await AssignBranchAsync(support.Id, tenantId, branchId, ct);
        return (support.Id, email, password);
    }

    private async Task DeleteUserAsync(Guid userId)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is not null) await userManager.DeleteAsync(user);
    }

    public async Task<AuthenticatedUser?> GetBranchSupportLoginAsync(Guid branchId, CancellationToken ct)
    {
        var userIds = await db.UserBranches.AsNoTracking()
            .Where(ub => ub.BranchId == branchId)
            .Select(ub => ub.UserId)
            .ToListAsync(ct);
        if (userIds.Count == 0) return null;

        // The support account is identified by its derived address, not by role — a
        // customer's own admin may well hold TenantAdmin too.
        var support = await userManager.Users
            .Where(u => userIds.Contains(u.Id) && u.IsActive && u.Email!.StartsWith("support+"))
            .OrderBy(u => u.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (support is null) return null;

        var roles = await userManager.GetRolesAsync(support);
        return new AuthenticatedUser(
            support.Id, support.Email!, support.FullName, support.TenantId,
            roles.ToList(), [branchId], support.MaxDiscountPercent);
    }

    public IReadOnlyList<string> GetAssignableRoles() =>
        AppRoles.All.Where(r => r != AppRoles.SuperAdmin).ToArray();

    /// <summary>Idempotent single-branch assignment; leaves any other assignments alone.</summary>
    private async Task AssignBranchAsync(Guid userId, Guid tenantId, Guid branchId, CancellationToken ct)
    {
        var already = await db.UserBranches
            .AnyAsync(ub => ub.UserId == userId && ub.BranchId == branchId, ct);
        if (already) return;

        db.UserBranches.Add(new UserBranch
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            BranchId = branchId
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Random password satisfying the configured Identity policy — length 8+, and at least
    /// one digit, lowercase, uppercase and non-alphanumeric (see AddIdentityCore in
    /// Infrastructure's DependencyInjection). Generated with
    /// <see cref="System.Security.Cryptography"/>, shown once, never persisted readably.
    /// </summary>
    private static string GeneratePassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";   // no I/O — these get read aloud
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%*?-_";                // safe in URLs, shells and CSVs
        const string all = upper + lower + digits + symbols;

        var chars = new List<char>
        {
            Pick(upper), Pick(lower), Pick(digits), Pick(symbols)
        };
        while (chars.Count < 14) chars.Add(Pick(all));

        // Shuffle so the guaranteed classes aren't always in the same positions.
        for (var i = chars.Count - 1; i > 0; i--)
        {
            var j = System.Security.Cryptography.RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars.ToArray());

        static char Pick(string set) =>
            set[System.Security.Cryptography.RandomNumberGenerator.GetInt32(set.Length)];
    }

    // --- helpers ---

    private Task<List<Guid>> LoadBranchIdsAsync(Guid userId, CancellationToken ct) =>
        db.UserBranches.AsNoTracking()
            .Where(ub => ub.UserId == userId)
            .Select(ub => ub.BranchId)
            .ToListAsync(ct);

    private static UserSummary ToSummary(AppUser u, IList<string> roles, IReadOnlyList<Guid> branchIds) =>
        new(u.Id, u.Email!, u.FullName, u.IsActive, u.CreatedAt, u.LastLoginAt,
            roles.ToList(), branchIds, u.MaxDiscountPercent);

    private string[] ValidateRoles(IEnumerable<string> roles)
    {
        var assignable = GetAssignableRoles().ToHashSet(StringComparer.Ordinal);
        var requested = roles.Distinct(StringComparer.Ordinal).ToArray();
        var unknown = requested.Where(r => !assignable.Contains(r)).ToArray();
        if (unknown.Length > 0)
            throw new IdentityOperationException(
                $"Unknown or non-assignable role(s): {string.Join(", ", unknown)}.");
        return requested;
    }

    private static IdentityOperationException FromIdentityResult(IdentityResult result)
    {
        var errors = result.Errors
            .GroupBy(e => e.Code, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.Select(e => e.Description).ToArray(),
                StringComparer.Ordinal);
        var msg = string.Join("; ", result.Errors.Select(e => e.Description));
        return new IdentityOperationException(msg, errors);
    }
}
