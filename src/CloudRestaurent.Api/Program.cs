using System.Text;
using CloudRestaurent.Api.Common;
using CloudRestaurent.Api.Hubs;
using CloudRestaurent.Application;
using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Modules;
using CloudRestaurent.Infrastructure;
using CloudRestaurent.Infrastructure.Identity;
using CloudRestaurent.Infrastructure.Modules;
using CloudRestaurent.Modules.Accounting;
using CloudRestaurent.Modules.Catalog;
using CloudRestaurent.Modules.Contacts;
using CloudRestaurent.Modules.Identity;
using CloudRestaurent.Modules.Inventory;
using CloudRestaurent.Modules.Pricing;
using CloudRestaurent.Modules.Restaurant;
using CloudRestaurent.Modules.SaaS;
using CloudRestaurent.Modules.Sales;
using CloudRestaurent.Modules.Tax;
using CloudRestaurent.Modules.Tenancy;
using Scalar.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Console for a dev terminal, plus a rolling file so an error that happened yesterday
// is still there today. Everything below can be overridden from appsettings.
builder.Host.UseSerilog((ctx, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        path: Path.Combine(AppContext.BaseDirectory, "logs", "log-.txt"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 31,
        fileSizeLimitBytes: 50_000_000,
        rollOnFileSizeLimit: true,
        shared: true,
        outputTemplate:
            "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}")
    // Errors also land in their own file, so "what broke" doesn't mean grepping
    // through a day of request logs.
    .WriteTo.Logger(l => l
        .Filter.ByIncludingOnly(e => e.Level >= Serilog.Events.LogEventLevel.Error)
        .WriteTo.File(
            path: Path.Combine(AppContext.BaseDirectory, "logs", "errors-.txt"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 90,
            shared: true,
            outputTemplate:
                "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}{NewLine}" +
                "  {Message:lj}{NewLine}{Exception}{NewLine}")));

// OpenTelemetry — traces + metrics. Console exporter for dev; OTLP wired but only
// activated when OTEL_EXPORTER_OTLP_ENDPOINT is set (so prod ops choose the backend
// at deploy time without a code change).
const string ServiceName = "CloudRestaurent.Api";
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(ServiceName, serviceVersion: "1.0.0"))
    .WithTracing(t =>
    {
        t.AddAspNetCoreInstrumentation(o =>
        {
            // Don't trace the health check / metrics scrape paths — they bury the noise floor.
            o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health")
                           && !ctx.Request.Path.StartsWithSegments("/metrics");
        });
        t.AddHttpClientInstrumentation();
        t.AddEntityFrameworkCoreInstrumentation(o => o.SetDbStatementForText = true);
        if (builder.Environment.IsDevelopment()) t.AddConsoleExporter();
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
            t.AddOtlpExporter();
    })
    .WithMetrics(m =>
    {
        m.AddAspNetCoreInstrumentation();
        m.AddHttpClientInstrumentation();
        m.AddRuntimeInstrumentation();
        if (builder.Environment.IsDevelopment()) m.AddConsoleExporter();
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
            m.AddOtlpExporter();
    });

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantContext, TenantContext>();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
builder.Services.AddScoped<IRequestAuditContext, HttpRequestAuditContext>();

// Module discovery — explicit list, not reflection. Mirrors UltimatePOS's
// modules_statuses.json activator. Each module's RegisterServices is invoked
// once, then a singleton IModuleRegistry exposes the enabled set to the runtime
// (e.g. AppDbContext.OnModelCreating, future quota-gating middleware).
IModuleInstaller[] moduleInstallers =
[
    new TenancyModule(),
    new IdentityModule(),
    new CatalogModule(),
    new PricingModule(),
    new InventoryModule(),
    new ContactsModule(),
    new SalesModule(),
    new RestaurantModule(),
    new TaxModule(),
    new AccountingModule(),
    new SaaSModule()
];

var moduleRegistry = new FileModuleRegistry(
    moduleInstallers,
    Path.Combine(builder.Environment.ContentRootPath, "modules_statuses.json"));

builder.Services.AddSingleton<IModuleRegistry>(moduleRegistry);

foreach (var module in moduleRegistry.EnabledModules)
    module.RegisterServices(builder.Services, builder.Configuration);

// Pass each module's assembly so MediatR + FluentValidation pick up handlers + validators
// that live in `Modules.X.Application`. Without this they silently fail to resolve.
var moduleAssemblies = moduleRegistry.EnabledModules
    .Select(m => m.GetType().Assembly)
    .Distinct()
    .ToArray();
builder.Services.AddApplication(moduleAssemblies);
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.PostConfigure<CloudRestaurent.Infrastructure.Persistence.SeedOptions>(
    o => o.IsDevelopment = builder.Environment.IsDevelopment());

var jwt = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>()
    ?? throw new InvalidOperationException("Missing 'Jwt' configuration section.");
// HMAC-SHA256 needs a 256-bit key; anything shorter can be guessed offline from one token.
if (!builder.Environment.IsDevelopment() && jwt.SigningKey.Length < 32)
    throw new InvalidOperationException(
        "Jwt:SigningKey must be at least 32 characters. Set it with the Jwt__SigningKey environment variable.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = "name",
            RoleClaimType = "role"
        };
        // A token outlives the decision to switch someone off, so check the account itself.
        // Remembered for 30 seconds: that is how long a deactivated user can carry on.
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                if (!Guid.TryParse(context.Principal?.FindFirst("sub")?.Value, out var userId))
                {
                    context.Fail("Token names no user.");
                    return;
                }
                var services = context.HttpContext.RequestServices;
                var cache = services.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
                var key = $"user-active:{userId}";
                if (!cache.TryGetValue(key, out var known) || known is not bool active)
                {
                    // Its own scope: the request's services must not be built before the
                    // request has a signed-in user.
                    await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
                    active = await scope.ServiceProvider
                        .GetRequiredService<CloudRestaurent.Application.Common.Abstractions.IIdentityService>()
                        .IsUserActiveAsync(userId, context.HttpContext.RequestAborted);
                    using var entry = cache.CreateEntry(key);
                    entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
                    entry.Value = active;
                }
                if (!active) context.Fail("This account has been switched off.");
            }
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddMemoryCache();
CloudRestaurent.Api.Common.PublicRateLimits.AddPublicRateLimits(builder.Services);
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider, PermissionPolicyProvider>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, PermissionAuthorizationHandler>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, VerticalAuthorizationHandler>();
builder.Services.AddScoped<CloudRestaurent.Application.Common.Abstractions.IVerticalContext, VerticalContext>();
// SuperAdmin is the top of the role hierarchy, so give it every role — otherwise the
// plain [Authorize(Roles = ...)] lists (which mostly don't name it) lock it out.
builder.Services.AddSingleton<Microsoft.AspNetCore.Authentication.IClaimsTransformation, SuperAdminRoleExpansion>();
// Which web origins may call the API from a browser. Empty outside Development means
// "none": the SPA is then expected on the same origin as the API, behind one proxy.
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (corsOrigins.Length == 0 && builder.Environment.IsDevelopment())
    corsOrigins = ["http://localhost:4200"];
// Trust X-Forwarded-For / -Proto from the reverse proxy so rate limits see the guest's
// address, not the proxy's. Loopback is trusted by default; list any other proxy here.
builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                       | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
    foreach (var proxy in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        if (System.Net.IPAddress.TryParse(proxy, out var ip)) o.KnownProxies.Add(ip);
});
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
    .WithOrigins(corsOrigins)
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

builder.Services.AddSignalR();
builder.Services.AddSingleton<IKitchenNotifier, SignalRKitchenNotifier>();

builder.Services.AddControllers();
builder.Services.AddOpenApi(options =>
    options.AddDocumentTransformer<BearerSecuritySchemeTransformer>());

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var initializer = scope.ServiceProvider.GetRequiredService<IDbInitializer>();
    await initializer.InitializeAsync();
}

if (app.Environment.IsDevelopment())
{
    // JSON document at /openapi/v1.json, browsable API reference at /scalar/v1.
    // Development-only: the contract is public to our own clients, not to the internet.
    app.MapOpenApi();
    app.MapScalarApiReference(options => options
        .WithTitle("CloudRestaurent API")
        .WithTheme(ScalarTheme.BluePlanet));
}

// Request logging goes OUTSIDE the exception handler so it records the status the client
// actually received. The other way round, the exception passes through Serilog before the
// handler converts it, and every handled NotFound/validation/business-rule error is logged
// as an unhandled 500 — which is exactly the noise that makes an error log useless.
app.UseForwardedHeaders();
app.UseSerilogRequestLogging();
app.UseExceptionHandler();
// Serve tenant uploads (logos, future images) from ContentRoot/wwwroot/uploads at /uploads/*.
// Configured explicitly with a PhysicalFileProvider so the request pipeline doesn't depend on
// WebRootPath being non-null — wwwroot may not exist on a fresh checkout, but uploaded files
// still need to be reachable as soon as the upload handler creates them.
var uploadRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "uploads");
Directory.CreateDirectory(uploadRoot);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(uploadRoot),
    RequestPath = "/uploads"
});
// HTTPS redirection is dev-noisy: VS often launches with the "https" profile and bounces
// http://localhost:5001 → https://localhost:7273 (untrusted dev cert), breaking Angular's
// CORS calls. Skip it in Development; production should be fronted by a reverse proxy
// that enforces TLS anyway.
if (!app.Environment.IsDevelopment())
    app.UseHttpsRedirection();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseMiddleware<CloudRestaurent.Api.Common.IdempotencyMiddleware>();
app.MapControllers();
// What a till knocks on to find out whether the server is back. Deliberately does nothing.
app.MapGet("/api/v1/ping", () => Results.NoContent()).AllowAnonymous();
app.MapHub<KitchenHub>("/hubs/kitchen");

app.Run();

public partial class Program;
