using System.Globalization;
using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Modules.Identity.Application.Auth;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudRestaurent.Api.Controllers;

[ApiController]
[Route("api/v1/auth")]
public sealed class AuthController(IMediator mediator) : ControllerBase
{
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<ActionResult<LoginResult>> Login(
        [FromBody] LoginCommand command,
        CancellationToken ct) =>
        Ok(await mediator.Send(command, ct));

    /// <summary>
    /// Exchange the caller's current token for a fresh one. The token itself is the
    /// credential, so this takes no body. Clients call it shortly before expiry.
    /// </summary>
    [HttpPost("renew")]
    [Authorize]
    public async Task<ActionResult<LoginResult>> Renew(CancellationToken ct)
    {
        // The new token must say what the old one said, so roles a SuperAdmin was lent
        // for this request are left out below.
        string? Claim(string type) => User.FindFirst(type)?.Value;

        if (!Guid.TryParse(Claim("sub"), out var userId) ||
            !Guid.TryParse(Claim(TenantClaims.TenantId), out var tenantId) ||
            !long.TryParse(Claim(TenantClaims.SessionStart), out var started))
            // Tokens issued before renewal existed carry no start time; they simply expire.
            throw new UnauthorizedException("This session cannot be renewed. Sign in again.");

        var branchIds = (Claim(TenantClaims.BranchIds) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(Guid.Parse).ToList();
        decimal? maxDiscount = decimal.TryParse(Claim(TenantClaims.MaxDiscount), NumberStyles.Number,
            CultureInfo.InvariantCulture, out var cap) ? cap : null;

        var current = new AuthenticatedUser(
            userId, Claim("email") ?? string.Empty, Claim("name") ?? string.Empty, tenantId,
            User.FindAll("role").Where(c => c.Issuer != SuperAdminRoleExpansion.ExpansionIssuer)
                .Select(c => c.Value).Distinct().ToList(),
            branchIds, maxDiscount);

        return Ok(await mediator.Send(
            new RenewSessionCommand(current, DateTimeOffset.FromUnixTimeSeconds(started)), ct));
    }
}
