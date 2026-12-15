namespace CloudRestaurent.Application.Common.Abstractions;

public interface IJwtTokenService
{
    /// <param name="sessionStartedAt">
    /// When the person actually signed in. Carried through renewals so a session cannot
    /// be stretched forever; omit for a fresh sign-in.
    /// </param>
    AccessToken Issue(AuthenticatedUser user, DateTimeOffset? sessionStartedAt = null);

    /// <summary>Longest a sign-in may be kept alive by renewing before the password is needed again.</summary>
    TimeSpan MaxSessionLength { get; }
}

public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);
