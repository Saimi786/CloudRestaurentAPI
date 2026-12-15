using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using MediatR;

namespace CloudRestaurent.Modules.Identity.Application.Auth;

/// <summary>
/// Swap a still-valid token for a fresh one, so a cashier in the middle of a shift is not
/// thrown to the login page every hour. The new token carries the same identity the old
/// one did (a support session stays a support session), but only while the account is
/// still active and only until the sign-in is <see cref="IJwtTokenService.MaxSessionLength"/> old.
/// </summary>
public sealed record RenewSessionCommand(AuthenticatedUser Current, DateTimeOffset SessionStartedAt)
    : IRequest<LoginResult>;

public sealed class RenewSessionHandler(IIdentityService identity, IJwtTokenService jwt)
    : IRequestHandler<RenewSessionCommand, LoginResult>
{
    public async Task<LoginResult> Handle(RenewSessionCommand request, CancellationToken ct)
    {
        var user = request.Current;
        if (DateTimeOffset.UtcNow - request.SessionStartedAt > jwt.MaxSessionLength)
            throw new UnauthorizedException("This session has been open too long. Sign in again.");

        var account = await identity.GetUserAsync(user.UserId, user.TenantId, ct);
        if (account is null || !account.IsActive)
            throw new UnauthorizedException("This account is no longer active.");

        if (!await identity.IsTenantActiveAsync(user.TenantId, ct))
            throw new UnauthorizedException("This business account is suspended. Please contact support.");

        var token = jwt.Issue(user, request.SessionStartedAt);
        return new LoginResult(
            token.Value, token.ExpiresAt,
            user.UserId, user.Email, user.FullName,
            user.TenantId, user.Roles, user.BranchIds, user.MaxDiscountPercent);
    }
}
