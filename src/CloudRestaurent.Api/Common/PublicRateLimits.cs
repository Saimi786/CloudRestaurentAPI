using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace CloudRestaurent.Api.Common;

/// <summary>
/// Limits for the signed-out endpoints, per client address. Reading a menu is cheap and a
/// whole table may share one café Wi-Fi address, so it is generous; sending an order
/// writes to a staff queue, so it is tight.
/// </summary>
public static class PublicRateLimits
{
    public const string Read = "public-read";
    public const string Write = "public-write";

    public static IServiceCollection AddPublicRateLimits(this IServiceCollection services) =>
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(Read, ctx => Window(ctx, Read, 120));
            o.AddPolicy(Write, ctx => Window(ctx, Write, 10));
        });

    private static RateLimitPartition<string> Window(HttpContext ctx, string policy, int perMinute) =>
        RateLimitPartition.GetFixedWindowLimiter(
            $"{policy}:{ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = perMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
}
