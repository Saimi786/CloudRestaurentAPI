namespace CloudRestaurent.Application.Common.Abstractions;

public interface IIdentityService
{
    Task<AuthenticatedUser?> ValidateCredentialsAsync(string email, string password, CancellationToken ct);

    /// <summary>False once the platform has suspended the business; its people may then neither sign in nor renew.</summary>
    /// <summary>The account and its business are both still switched on.</summary>
    Task<bool> IsUserActiveAsync(Guid userId, CancellationToken ct);

    Task<bool> IsTenantActiveAsync(Guid tenantId, CancellationToken ct);

    Task<IReadOnlyList<UserSummary>> ListUsersAsync(Guid tenantId, bool includeInactive, CancellationToken ct);
    Task<UserSummary?> GetUserAsync(Guid id, Guid tenantId, CancellationToken ct);
    Task<UserSummary> CreateUserAsync(CreateUserInput input, CancellationToken ct);
    Task<UserSummary> UpdateUserAsync(Guid id, Guid tenantId, UpdateUserInput input, CancellationToken ct);
    Task ResetPasswordAsync(Guid id, Guid tenantId, string newPassword, CancellationToken ct);
    Task DeactivateUserAsync(Guid id, Guid tenantId, CancellationToken ct);

    Task SetBranchAssignmentsAsync(Guid userId, Guid tenantId, IReadOnlyList<Guid> branchIds, CancellationToken ct);

    /// <summary>
    /// SuperAdmin-only: list users assigned to a specific branch, regardless of which
    /// tenant they belong to. Used by the Manage Location page.
    /// </summary>
    Task<IReadOnlyList<UserSummary>> ListUsersByBranchAsync(Guid branchId, CancellationToken ct);

    /// <summary>
    /// SuperAdmin-only: reset any user's password regardless of which tenant they belong
    /// to. Used by the Manage Location page so the platform operator can rescue locked-out
    /// franchise admins without impersonation.
    /// </summary>
    Task ResetPasswordCrossTenantAsync(Guid userId, string newPassword, CancellationToken ct);

    /// <summary>
    /// Every location gets two accounts the moment it exists: a platform-owned support
    /// login (ours, for assisting the customer) and the customer's own store admin.
    /// Both are branch-scoped through <c>UserBranch</c> so the Manage Location page and
    /// the branch pickers actually have someone to show.
    ///
    /// The support account's password is generated here and returned exactly once — it is
    /// never stored in readable form. Quick-login doesn't need it (it mints a token
    /// directly), so the caller only needs to surface it if a human must type it.
    /// Idempotent: a location that already has a support account keeps it.
    /// </summary>
    Task<LocationUsersResult> ProvisionLocationUsersAsync(ProvisionLocationUsersInput input, CancellationToken ct);

    /// <summary>
    /// The support half of <see cref="ProvisionLocationUsersAsync"/> on its own, for
    /// locations that already exist and predate support accounts. Idempotent; returns the
    /// generated password only when it actually created the account.
    /// </summary>
    Task<(Guid UserId, string Email, string? Password)> EnsureLocationSupportUserAsync(
        Guid tenantId, string tenantSlug, Guid branchId, string branchName, string branchCode,
        CancellationToken ct);

    /// <summary>
    /// The platform support account attached to a branch, shaped for token issuing.
    /// Backs SuperAdmin quick-login. Null when the branch has no support account.
    /// </summary>
    Task<AuthenticatedUser?> GetBranchSupportLoginAsync(Guid branchId, CancellationToken ct);

    /// <summary>Conventional, stable support address for a location: support+{slug}-{code}@platform.local.</summary>
    static string SupportEmailFor(string tenantSlug, string branchCode) =>
        $"support+{tenantSlug.Trim().ToLowerInvariant()}-{branchCode.Trim().ToLowerInvariant()}@platform.local";

    IReadOnlyList<string> GetAssignableRoles();
}

/// <summary>
/// Store-admin details come from whoever creates the location (a real person at the
/// customer); the support account is derived, so it needs no input beyond the location.
/// </summary>
public sealed record ProvisionLocationUsersInput(
    Guid TenantId,
    string TenantSlug,
    Guid BranchId,
    string BranchName,
    string BranchCode,
    string AdminEmail,
    string AdminFullName,
    string AdminPassword);

public sealed record LocationUsersResult(
    Guid SupportUserId,
    string SupportEmail,
    // Generated, shown once. Null when the support account already existed.
    string? SupportPassword,
    Guid AdminUserId,
    string AdminEmail);

public sealed record AuthenticatedUser(
    Guid UserId,
    string Email,
    string FullName,
    Guid TenantId,
    IReadOnlyList<string> Roles,
    IReadOnlyList<Guid> BranchIds,
    decimal? MaxDiscountPercent);

public sealed record UserSummary(
    Guid Id,
    string Email,
    string FullName,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt,
    IReadOnlyList<string> Roles,
    IReadOnlyList<Guid> BranchIds,
    decimal? MaxDiscountPercent);

public sealed record CreateUserInput(
    string Email,
    string FullName,
    Guid TenantId,
    string Password,
    IReadOnlyList<string> Roles,
    IReadOnlyList<Guid> BranchIds,
    decimal? MaxDiscountPercent);

public sealed record UpdateUserInput(
    string FullName,
    bool IsActive,
    IReadOnlyList<string> Roles,
    IReadOnlyList<Guid> BranchIds,
    decimal? MaxDiscountPercent);

/// <summary>Thrown by Infrastructure when Identity rejects an op (bad password, dup email, etc.).</summary>
public sealed class IdentityOperationException(string message, IReadOnlyDictionary<string, string[]>? errors = null)
    : Exception(message)
{
    public IReadOnlyDictionary<string, string[]>? Errors { get; } = errors;
}
