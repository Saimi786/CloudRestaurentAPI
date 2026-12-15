namespace CloudRestaurent.Infrastructure.Persistence;

/// <summary>
/// What the database initializer is allowed to create at startup. Bound from the "Seed"
/// configuration section.
/// </summary>
public sealed class SeedOptions
{
    public const string SectionName = "Seed";

    /// <summary>
    /// Create the demo restaurant, its admin login and sample menu. Null means "only in
    /// Development": a live deployment must never come up with a well-known login in it.
    /// </summary>
    public bool? DemoData { get; set; }

    /// <summary>
    /// Password for the platform SuperAdmin when that account is first created. Required
    /// outside Development; supply it through an environment variable or a secret store,
    /// never a committed file.
    /// </summary>
    public string? SuperAdminPassword { get; set; }

    /// <summary>Set by the host from the environment; not read from configuration.</summary>
    public bool IsDevelopment { get; set; }
}
