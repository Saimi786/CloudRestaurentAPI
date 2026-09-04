using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Domain.Tenants;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Tenancy.Application.Platform;

/// <summary>
/// SuperAdmin "add a location to a tenant" — used by the Manage Business → Locations tab.
/// Cross-tenant (IgnoreQueryFilters) since the operator need not belong to the target tenant.
/// When the tenant has no Company yet (fresh tenants don't), a default one named after the
/// business is seeded automatically so the Branch has an owner.
/// </summary>
public sealed record CreatePlatformBranchCommand(
    Guid TenantId,
    string Name,
    string Code,
    string? PhoneNumber,
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? State,
    string? Country,
    string? PostalCode,
    string TimeZone,
    Guid? CompanyId,
    string AdminEmail,
    string AdminFullName,
    string AdminPassword) : IRequest<CreatedPlatformBranch>;

/// <summary>
/// Add-location result. Mirrors tenant creation: the generated support password is
/// readable exactly once, here.
/// </summary>
public sealed record CreatedPlatformBranch(
    PlatformBranchDto Branch,
    string SupportEmail,
    string? SupportPassword,
    string LocationAdminEmail);

public sealed class CreatePlatformBranchValidator : AbstractValidator<CreatePlatformBranchCommand>
{
    public CreatePlatformBranchValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Code).NotEmpty().MaximumLength(50)
            .Matches("^[A-Za-z0-9-]+$")
            .WithMessage("Code may only contain letters, digits, and hyphens.");
        RuleFor(x => x.PhoneNumber).MaximumLength(50);
        RuleFor(x => x.TimeZone).NotEmpty().MaximumLength(50);

        // Every location opens staffed — see ProvisionLocationUsersAsync.
        RuleFor(x => x.AdminEmail).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.AdminFullName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.AdminPassword).NotEmpty().MinimumLength(8);
    }
}

public sealed class CreatePlatformBranchHandler(IAppDbContext db, IIdentityService identity)
    : IRequestHandler<CreatePlatformBranchCommand, CreatedPlatformBranch>
{
    public async Task<CreatedPlatformBranch> Handle(CreatePlatformBranchCommand req, CancellationToken ct)
    {
        var tenant = await db.Set<Tenant>().FirstOrDefaultAsync(t => t.Id == req.TenantId, ct)
            ?? throw new NotFoundException("Tenant", req.TenantId);

        var company = await ResolveCompanyAsync(db, tenant, req.CompanyId, ct);

        var code = req.Code.Trim().ToUpperInvariant();
        var codeTaken = await db.Set<Branch>().IgnoreQueryFilters()
            .AnyAsync(b => b.CompanyId == company.Id && b.Code == code, ct);
        if (codeTaken)
            throw new ConflictException($"A location with code '{code}' already exists in this business.");

        var location = new Location(
            req.AddressLine1, req.AddressLine2, req.City, req.State, req.Country, req.PostalCode,
            null, null, string.IsNullOrWhiteSpace(req.TimeZone) ? "Asia/Karachi" : req.TimeZone.Trim());

        var branch = new Branch(
            Guid.NewGuid(), tenant.Id, company.Id, req.Name.Trim(), code, location);
        branch.SetPhoneNumber(req.PhoneNumber);
        db.Set<Branch>().Add(branch);
        await db.SaveChangesAsync(ct);

        // A location is only usable once it has people on it: platform support + store admin.
        var users = await identity.ProvisionLocationUsersAsync(
            new ProvisionLocationUsersInput(
                tenant.Id, tenant.Slug, branch.Id, branch.Name, branch.Code,
                req.AdminEmail, req.AdminFullName, req.AdminPassword),
            ct);

        var dto = new PlatformBranchDto(
            branch.Id, company.Id, company.Name,
            branch.Name, branch.Code, branch.PhoneNumber,
            branch.Location.City, branch.Location.State, branch.Location.Country, branch.Location.AddressLine1,
            branch.Location.TimeZone, branch.IsActive);

        return new CreatedPlatformBranch(
            dto, users.SupportEmail, users.SupportPassword, users.AdminEmail);
    }

    /// <summary>
    /// Resolve the company that owns the new location. Explicit id → verify it belongs to
    /// the tenant; otherwise reuse the tenant's first company, seeding a default one if none.
    /// </summary>
    private static async Task<Company> ResolveCompanyAsync(
        IAppDbContext db, Tenant tenant, Guid? companyId, CancellationToken ct)
    {
        if (companyId is { } id)
        {
            var picked = await db.Set<Company>().IgnoreQueryFilters()
                .FirstOrDefaultAsync(c => c.Id == id, ct)
                ?? throw new NotFoundException("Company", id);
            if (picked.TenantId != tenant.Id)
                throw new BusinessRuleException("Company does not belong to the target tenant.");
            return picked;
        }

        var existing = await db.Set<Company>().IgnoreQueryFilters()
            .Where(c => c.TenantId == tenant.Id)
            .OrderBy(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (existing is not null) return existing;

        var seeded = new Company(Guid.NewGuid(), tenant.Id, tenant.Name, tenant.Name, "PKR");
        db.Set<Company>().Add(seeded);
        return seeded;
    }
}
