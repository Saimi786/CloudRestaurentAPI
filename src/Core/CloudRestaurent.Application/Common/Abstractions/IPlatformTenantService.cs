namespace CloudRestaurent.Application.Common.Abstractions;

/// <summary>
/// Platform-level (SuperAdmin) tenant administration. Every method bypasses
/// the per-tenant query filter — these calls intentionally cross the tenant
/// boundary, which only callers with <c>Platform.ManageTenants</c> may do.
///
/// Tenant CRUD lives here (not in the regular Tenancy module) because creation
/// also seeds an initial admin <see cref="AppUser"/>, which requires
/// <see cref="IIdentityService"/> + the ASP.NET Identity <c>UserManager</c>.
/// </summary>
public interface IPlatformTenantService
{
    Task<IReadOnlyList<PlatformTenantListItem>> ListAsync(bool includeInactive, CancellationToken ct);
    Task<PlatformTenantDetails> GetAsync(Guid tenantId, CancellationToken ct);

    Task<PlatformTenantCreated> CreateAsync(CreatePlatformTenantInput input, CancellationToken ct);
    Task<PlatformTenantDetails> UpdateAsync(Guid tenantId, UpdatePlatformTenantInput input, CancellationToken ct);
    Task SetActiveAsync(Guid tenantId, bool isActive, CancellationToken ct);
}

public sealed record PlatformTenantListItem(
    Guid Id,
    string Name,
    string Slug,
    int BusinessType,
    int Plan,
    bool IsActive,
    string? LogoUrl,
    DateTimeOffset CreatedAt,
    int CompanyCount,
    int BranchCount,
    int UserCount);

public sealed record PlatformTenantDetails(
    Guid Id,
    string Name,
    string Slug,
    int BusinessType,
    int Plan,
    bool IsActive,
    string? LogoUrl,
    DateTimeOffset CreatedAt,
    int CompanyCount,
    int BranchCount,
    int UserCount,
    string? AdminEmail);

public sealed record CreatePlatformTenantInput(
    string Name,
    string Slug,
    int BusinessType,
    int Plan,
    string AdminEmail,
    string AdminFullName,
    string AdminPassword,
    CreateTenantLocationInput Location);

/// <summary>
/// The first location (Branch) of a brand-new tenant. Mandatory: a business with no
/// location can't trade, and every screen that pivots on a branch would have nothing to
/// select. <see cref="IPlatformTenantService.CreateAsync"/> also creates a default Company
/// (named after the business) to own it — a new tenant has none otherwise — and provisions
/// the location's two accounts (platform support + store admin).
/// </summary>
public sealed record CreateTenantLocationInput(
    string Name,
    string Code,
    string? PhoneNumber,
    string? AddressLine1,
    string? City,
    string? Country,
    string TimeZone,
    string AdminEmail,
    string AdminFullName,
    string AdminPassword);

/// <summary>
/// Create result. Carries the seeded location's ids plus the generated support password,
/// which is readable exactly once — here — and nowhere afterwards.
/// </summary>
public sealed record PlatformTenantCreated(
    PlatformTenantDetails Tenant,
    Guid BranchId,
    string BranchName,
    string SupportEmail,
    string? SupportPassword,
    string LocationAdminEmail);

public sealed record UpdatePlatformTenantInput(
    string Name,
    int Plan);
