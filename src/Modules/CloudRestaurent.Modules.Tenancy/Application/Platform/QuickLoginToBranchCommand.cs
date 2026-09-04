using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CloudRestaurent.Modules.Tenancy.Application.Platform;

/// <summary>
/// SuperAdmin "quick login" from the Manage Location page: mints a token for the
/// location's platform support account so the operator lands inside the customer's
/// tenant, scoped to that one branch, without knowing anyone's password.
///
/// Deliberately not password-based — the support password is generated once and
/// never stored readably, so impersonation goes through the token service directly.
/// Guarded by Platform.ManageTenants at the controller and logged as a warning, since
/// this is the one call in the system that crosses the tenant boundary as a user.
/// </summary>
public sealed record QuickLoginToBranchCommand(Guid BranchId) : IRequest<QuickLoginResult>;

public sealed record QuickLoginResult(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    Guid UserId,
    string Email,
    string FullName,
    Guid TenantId,
    string TenantName,
    Guid BranchId,
    string BranchName,
    IReadOnlyList<string> Roles,
    IReadOnlyList<Guid> BranchIds,
    decimal? MaxDiscountPercent);

public sealed class QuickLoginToBranchValidator : AbstractValidator<QuickLoginToBranchCommand>
{
    public QuickLoginToBranchValidator() => RuleFor(x => x.BranchId).NotEmpty();
}

public sealed class QuickLoginToBranchHandler(
    IAppDbContext db,
    IIdentityService identity,
    IJwtTokenService jwt,
    ILogger<QuickLoginToBranchHandler> logger)
    : IRequestHandler<QuickLoginToBranchCommand, QuickLoginResult>
{
    public async Task<QuickLoginResult> Handle(QuickLoginToBranchCommand req, CancellationToken ct)
    {
        var branch = await db.Set<Branch>().IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == req.BranchId, ct)
            ?? throw new NotFoundException("Branch", req.BranchId);

        var tenant = await db.Set<Domain.Tenants.Tenant>().AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == branch.TenantId, ct)
            ?? throw new NotFoundException("Tenant", branch.TenantId);

        var support = await identity.GetBranchSupportLoginAsync(branch.Id, ct)
            ?? throw new BusinessRuleException(
                "This location has no support account to sign in as. Locations created " +
                "before support accounts existed are provisioned on the next API restart.");

        var token = jwt.Issue(support);

        logger.LogWarning(
            "Quick login issued for support account {SupportEmail} into tenant {TenantName} ({TenantId}), branch {BranchName} ({BranchId}).",
            support.Email, tenant.Name, tenant.Id, branch.Name, branch.Id);

        return new QuickLoginResult(
            token.Value, token.ExpiresAt,
            support.UserId, support.Email, support.FullName,
            tenant.Id, tenant.Name, branch.Id, branch.Name,
            support.Roles, support.BranchIds, support.MaxDiscountPercent);
    }
}
