using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Accounting.Domain;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Inventory.Domain;
using CloudRestaurent.Domain.Common;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudRestaurent.Infrastructure.Persistence;

public sealed class DbInitializer(
    AppDbContext db,
    UserManager<AppUser> userManager,
    RoleManager<AppRole> roleManager,
    IIdentityService identity,
    IOptions<SeedOptions> seedOptions,
    ILogger<DbInitializer> logger) : IDbInitializer
{
    private readonly SeedOptions _seed = seedOptions.Value;
    private bool SeedDemoData => _seed.DemoData ?? _seed.IsDevelopment;

    private static readonly Guid DemoTenantId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid DemoCompanyId = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid DemoBranchId = new("33333333-3333-3333-3333-333333333333");
    private const string AdminEmail = "admin@demo.local";
    private const string AdminPassword = "Admin@12345!";
    private const string SuperAdminEmail = "superadmin@platform.local";
    private const string SuperAdminPassword = "SuperAdmin@123!";

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await db.Database.MigrateAsync(ct);

        await EnsureRolesAsync();
        await EnsureRolePermissionsAsync(ct);
        if (SeedDemoData)
        {
            await EnsureDemoTenantAsync(ct);
            await EnsureSuperAdminUserAsync();
            await EnsureAdminUserAsync();
            await EnsureCatalogSeedAsync(ct);
            await EnsureRestaurantSeedAsync(ct);
        }
        else
        {
            // A live deployment gets the platform operator's account and nothing else;
            // real businesses are created from the SuperAdmin screens.
            await EnsurePlatformTenantAsync(ct);
            await EnsureSuperAdminUserAsync();
            await RefuseWellKnownDemoLoginAsync();
        }
        await EnsureTenantDefaultsAsync(ct);
        await EnsureStockOnBooksAsync(ct);
        await EnsureLocationSupportUsersAsync(ct);

        logger.LogInformation("Database initialization complete.");
    }

    /// <summary>
    /// Stock counted in before the ledger followed stock never reached it, so the Inventory
    /// account would go negative as that stock is sold. Once per tenant, bring the account to
    /// what the shelves are worth, against the owner's equity.
    /// </summary>
    private async Task EnsureStockOnBooksAsync(CancellationToken ct)
    {
        const string source = "StockTrueUp";
        var done = (await db.Set<AccountTransaction>().IgnoreQueryFilters()
            .Where(t => t.SourceType == source).Select(t => t.TenantId).Distinct().ToListAsync(ct)).ToHashSet();
        var accounts = await db.Accounts.IgnoreQueryFilters()
            .Where(a => a.Code == "1200" || a.Code == "3000").ToListAsync(ct);

        foreach (var books in accounts.GroupBy(a => a.TenantId).Where(g => !done.Contains(g.Key)))
        {
            var inventory = books.FirstOrDefault(a => a.Code == "1200");
            var equity = books.FirstOrDefault(a => a.Code == "3000");
            if (inventory is null || equity is null) continue;

            var worth = (await (
                    from b in db.Set<StockBalance>().IgnoreQueryFilters()
                    join p in db.Set<Product>().IgnoreQueryFilters() on b.ProductId equals p.Id
                    where b.TenantId == books.Key && b.Quantity != 0
                    select new { b.Quantity, p.IsSold, List = p.BasePrice.Amount, Cost = EF.Property<decimal?>(p, "CostPriceAmount") })
                .ToListAsync(ct)).Sum(x => x.Quantity * StockCost.Of(x.Cost, x.List, x.IsSold));
            var booked = (await db.Set<AccountTransaction>().IgnoreQueryFilters()
                    .Where(t => t.TenantId == books.Key && t.AccountId == inventory.Id)
                    .GroupBy(t => t.Side).Select(g => new { Side = g.Key, Total = g.Sum(t => t.Amount) }).ToListAsync(ct))
                .Sum(x => x.Side == LedgerSide.Debit ? x.Total : -x.Total);
            var missing = Math.Round(worth - booked, 4);
            if (Math.Abs(missing) < 0.01m) continue;

            foreach (var (account, debit) in new[] { (inventory, missing > 0), (equity, missing < 0) })
                db.Set<AccountTransaction>().Add(new AccountTransaction(
                    Guid.NewGuid(), books.Key, account.Id, debit ? LedgerSide.Debit : LedgerSide.Credit,
                    Math.Abs(missing), "PKR", source, books.Key, "Stock already held, brought onto the books",
                    $"STOCKOPEN-{books.Key:N}", DateTimeOffset.UtcNow));
        }
        await db.SaveChangesAsync(ct);
    }

    private record SeedAccount(string Code, string Name, AccountClass Class, bool IsCashOrBank = false);

    private static readonly SeedAccount[] DefaultChartOfAccounts =
    [
        // Assets — debit-natured
        new("1000", "Cash",                AccountClass.Asset,   IsCashOrBank: true),
        new("1010", "Bank",                AccountClass.Asset,   IsCashOrBank: true),
        new("1020", "Mobile Wallet",       AccountClass.Asset,   IsCashOrBank: true),
        new("1100", "Accounts Receivable", AccountClass.Asset),
        new("1200", "Inventory",           AccountClass.Asset),
        // Liabilities — credit-natured
        new("2100", "Accounts Payable",    AccountClass.Liability),
        new("2200", "Tax Payable",         AccountClass.Liability),
        // Equity
        new("3000", "Owner's Equity",      AccountClass.Equity),
        // Revenue — credit-natured
        new("4000", "Sales Revenue",       AccountClass.Revenue),
        new("4500", "Discounts Given",     AccountClass.Revenue),  // contra-revenue, debit-natured in practice
        // Expenses — debit-natured
        new("5000", "Cost of Goods Sold",  AccountClass.Expense),
        new("5100", "General Expense",     AccountClass.Expense),
        new("5200", "Stock Loss & Adjustments", AccountClass.Expense)
    ];

    /// <summary>
    /// Seed the default chart of accounts for a tenant, skipping any account code the
    /// tenant already has. Entities are added to the context but NOT saved — the caller
    /// owns the transaction. Without these accounts <c>LedgerPoster</c> silently posts
    /// nothing (it bails when "4000"/"2200" are missing), so a brand-new tenant would
    /// take sales with no GL trail at all.
    /// </summary>
    public static void SeedDefaultChartOfAccounts(AppDbContext db, Guid tenantId, IEnumerable<string>? existingCodes = null)
    {
        var have = existingCodes is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(existingCodes, StringComparer.OrdinalIgnoreCase);

        foreach (var seed in DefaultChartOfAccounts)
        {
            if (!have.Add(seed.Code)) continue;
            db.Accounts.Add(new Account(
                Guid.NewGuid(), tenantId, seed.Code, seed.Name, seed.Class,
                isSystem: true, isCashOrBank: seed.IsCashOrBank));
        }
    }

    /// <summary>
    /// Self-healing pass over *every* tenant, not just Demo: tenants created through the
    /// platform console before these defaults existed would otherwise be left without a
    /// chart of accounts (no GL postings) or units (can't create products).
    /// </summary>
    private async Task EnsureTenantDefaultsAsync(CancellationToken ct)
    {
        var tenantIds = await db.Tenants.IgnoreQueryFilters().Select(t => t.Id).ToListAsync(ct);

        var codesByTenant = (await db.Accounts.IgnoreQueryFilters()
                .Select(a => new { a.TenantId, a.Code }).ToListAsync(ct))
            .GroupBy(x => x.TenantId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Code).ToList());

        var tenantsWithUnits = (await db.UnitGroups.IgnoreQueryFilters()
            .Select(g => g.TenantId).Distinct().ToListAsync(ct)).ToHashSet();

        foreach (var tenantId in tenantIds)
        {
            SeedDefaultChartOfAccounts(db, tenantId, codesByTenant.GetValueOrDefault(tenantId));

            if (!tenantsWithUnits.Contains(tenantId))
                SeedDefaultUnitGroups(db, tenantId);
        }

        var accounts = db.ChangeTracker.Entries<Account>().Count(e => e.State == EntityState.Added);
        var unitGroups = db.ChangeTracker.Entries<UnitGroup>().Count(e => e.State == EntityState.Added);

        if (accounts > 0 || unitGroups > 0)
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "Backfilled tenant defaults: {Accounts} accounts, {UnitGroups} unit groups.",
                accounts, unitGroups);
        }
    }

    /// <summary>
    /// Every location carries a platform support account (see
    /// <c>IIdentityService.ProvisionLocationUsersAsync</c>). Locations created before that
    /// rule existed have none, which leaves the Manage Location page empty and quick-login
    /// with nobody to sign in as — so back-fill them here. The store admin can't be
    /// back-filled: that's a real person whose address only the operator knows.
    /// </summary>
    private async Task EnsureLocationSupportUsersAsync(CancellationToken ct)
    {
        var branches = await db.Branches.IgnoreQueryFilters().AsNoTracking()
            .Join(db.Tenants, b => b.TenantId, t => t.Id,
                (b, t) => new { b.Id, b.TenantId, b.Name, b.Code, t.Slug })
            .ToListAsync(ct);

        var created = 0;
        foreach (var b in branches)
        {
            var (_, _, password) = await identity.EnsureLocationSupportUserAsync(
                b.TenantId, b.Slug, b.Id, b.Name, b.Code, ct);
            if (password is not null) created++;
        }

        if (created > 0)
            logger.LogInformation("Provisioned {Count} missing location support account(s).", created);
    }

    private async Task EnsureRolesAsync()
    {
        foreach (var roleName in AppRoles.All)
        {
            if (!await roleManager.RoleExistsAsync(roleName))
                await roleManager.CreateAsync(new AppRole(roleName));
        }
    }

    /// <summary>
    /// Seed missing role↔permission rows from <see cref="AppPermissions.DefaultsByRole"/>.
    /// We only ADD missing rows — never remove — so a tenant admin's runtime edits survive
    /// service restarts.
    /// </summary>
    private async Task EnsureRolePermissionsAsync(CancellationToken ct)
    {
        var existingByRole = await db.RolePermissions.AsNoTracking()
            .GroupBy(rp => rp.RoleId)
            .ToDictionaryAsync(g => g.Key, g => g.Select(x => x.Permission).ToHashSet(), ct);

        foreach (var (roleName, perms) in AppPermissions.DefaultsByRole)
        {
            var role = await roleManager.FindByNameAsync(roleName);
            if (role is null) continue;
            var existing = existingByRole.GetValueOrDefault(role.Id) ?? new HashSet<string>();
            foreach (var p in perms)
            {
                if (existing.Contains(p)) continue;
                db.RolePermissions.Add(new RolePermission
                {
                    Id = Guid.NewGuid(), RoleId = role.Id, Permission = p
                });
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task EnsureDemoTenantAsync(CancellationToken ct)
    {
        if (await db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == DemoTenantId, ct))
            return;

        var tenant = new Tenant(DemoTenantId, "Demo Restaurant", "demo",
            BusinessType.Restaurant, SubscriptionPlan.Premium);
        db.Tenants.Add(tenant);

        var company = new Company(DemoCompanyId, DemoTenantId,
            "Demo Foods", "Demo Foods Pvt Ltd", "PKR");
        db.Companies.Add(company);

        var branch = new Branch(DemoBranchId, DemoTenantId, DemoCompanyId,
            "Main Branch", "MAIN",
            new Location(
                AddressLine1: "123 Main Street",
                AddressLine2: null,
                City: "Karachi",
                State: "Sindh",
                Country: "Pakistan",
                PostalCode: "75500",
                Latitude: 24.8607,
                Longitude: 67.0011,
                TimeZone: "Asia/Karachi"));
        db.Branches.Add(branch);

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded Demo tenant {TenantId}", DemoTenantId);
    }

    /// <summary>
    /// The SuperAdmin account has to belong to some tenant (the user table requires one).
    /// Without demo data that home is an empty "Platform" tenant: no company, no branch,
    /// nothing to sell.
    /// </summary>
    private async Task EnsurePlatformTenantAsync(CancellationToken ct)
    {
        if (await db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == DemoTenantId, ct))
            return;

        db.Tenants.Add(new Tenant(DemoTenantId, "Platform", "platform",
            BusinessType.Restaurant, SubscriptionPlan.Premium));
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded Platform tenant {TenantId}", DemoTenantId);
    }

    /// <summary>
    /// A database that was seeded with demo data and then pointed at by a live deployment
    /// still holds the demo admin with a password printed in the docs. Starting anyway
    /// would be shipping an open door, so stop and say what to do.
    /// </summary>
    private async Task RefuseWellKnownDemoLoginAsync()
    {
        var admin = await userManager.FindByEmailAsync(AdminEmail);
        if (admin is not null && admin.IsActive && await userManager.CheckPasswordAsync(admin, AdminPassword))
            throw new InvalidOperationException(
                $"This database contains the demo login {AdminEmail} with its default password. " +
                "Change that password or deactivate the account before running outside Development.");
    }

    /// <summary>
    /// Seed the platform-level SuperAdmin. This is a separate account from any tenant
    /// admin — mirrors UltimatePOS's split where superadmin / business-admin are distinct
    /// logins. The user lives inside the demo tenant for FK purposes but their SuperAdmin
    /// role bypasses tenant query filters across the whole platform.
    /// </summary>
    private async Task EnsureSuperAdminUserAsync()
    {
        // Development keeps the documented password so a fresh checkout just works.
        // Anywhere else the password must be supplied, and the documented one is refused.
        var configured = string.IsNullOrWhiteSpace(_seed.SuperAdminPassword) ? null : _seed.SuperAdminPassword;
        if (!_seed.IsDevelopment && configured == SuperAdminPassword)
            throw new InvalidOperationException(
                "Seed:SuperAdminPassword is set to the development default. Choose a different password.");
        var password = configured ?? (_seed.IsDevelopment ? SuperAdminPassword : null);

        var superAdmin = await userManager.FindByEmailAsync(SuperAdminEmail);
        if (superAdmin is not null && !_seed.IsDevelopment
            && await userManager.CheckPasswordAsync(superAdmin, SuperAdminPassword))
        {
            // The account exists with the development password (a dev database being
            // promoted). Replace it rather than run with a password anyone can look up.
            if (password is null)
                throw new InvalidOperationException(
                    $"{SuperAdminEmail} still has the development password. " +
                    "Set Seed:SuperAdminPassword (environment variable Seed__SuperAdminPassword) to replace it.");
            var token = await userManager.GeneratePasswordResetTokenAsync(superAdmin);
            var reset = await userManager.ResetPasswordAsync(superAdmin, token, password);
            if (!reset.Succeeded)
                throw new InvalidOperationException(
                    "Failed to replace the SuperAdmin password: " + string.Join("; ",
                        reset.Errors.Select(e => e.Description)));
            logger.LogWarning("Replaced the development password on {Email}", SuperAdminEmail);
        }

        if (superAdmin is null)
        {
            if (password is null)
                throw new InvalidOperationException(
                    "No SuperAdmin account exists and no password was supplied for one. " +
                    "Set Seed:SuperAdminPassword (environment variable Seed__SuperAdminPassword) for the first start.");

            superAdmin = new AppUser
            {
                Id = Guid.NewGuid(),
                UserName = SuperAdminEmail,
                Email = SuperAdminEmail,
                EmailConfirmed = true,
                FullName = "Platform SuperAdmin",
                TenantId = DemoTenantId,
                IsActive = true
            };
            var result = await userManager.CreateAsync(superAdmin, password);
            if (!result.Succeeded)
                throw new InvalidOperationException(
                    "Failed to create SuperAdmin user: " + string.Join("; ",
                        result.Errors.Select(e => e.Description)));
            logger.LogInformation("Seeded SuperAdmin user {Email}", SuperAdminEmail);
        }

        if (!await userManager.IsInRoleAsync(superAdmin, AppRoles.SuperAdmin))
            await userManager.AddToRoleAsync(superAdmin, AppRoles.SuperAdmin);
    }

    private async Task EnsureAdminUserAsync()
    {
        var admin = await userManager.FindByEmailAsync(AdminEmail);
        if (admin is null)
        {
            admin = new AppUser
            {
                Id = Guid.NewGuid(),
                UserName = AdminEmail,
                Email = AdminEmail,
                EmailConfirmed = true,
                FullName = "Demo Admin",
                TenantId = DemoTenantId,
                IsActive = true
            };
            var result = await userManager.CreateAsync(admin, AdminPassword);
            if (!result.Succeeded)
                throw new InvalidOperationException(
                    "Failed to create admin user: " + string.Join("; ",
                        result.Errors.Select(e => e.Description)));
            logger.LogInformation("Seeded admin user {Email}", AdminEmail);
        }

        if (!await userManager.IsInRoleAsync(admin, AppRoles.TenantAdmin))
            await userManager.AddToRoleAsync(admin, AppRoles.TenantAdmin);

        // Migrate older installs: this account used to double as SuperAdmin to keep the
        // seed minimal. Strip that role so the two responsibilities are split — the
        // dedicated superadmin@platform.local account now owns platform powers.
        if (await userManager.IsInRoleAsync(admin, AppRoles.SuperAdmin))
        {
            await userManager.RemoveFromRoleAsync(admin, AppRoles.SuperAdmin);
            logger.LogInformation(
                "Removed SuperAdmin role from {Email} (use {Super} for platform admin)",
                AdminEmail, SuperAdminEmail);
        }
    }

    private record SeedUnitGroup(string Name, (string Code, string Name, decimal Factor)[] Units);

    private static readonly SeedUnitGroup[] DefaultUnitGroups =
    [
        new("Count",  [
            ("PCS", "Piece",  1m),
            ("DOZ", "Dozen",  12m),
            ("PLT", "Plate",  1m)   // restaurant-specific portion unit
        ]),
        new("Mass",   [
            ("GM",  "Gram",     1m),
            ("KG",  "Kilogram", 1000m)
        ]),
        new("Volume", [
            ("ML",  "Millilitre", 1m),
            ("LTR", "Litre",      1000m)
        ])
    ];

    /// <summary>
    /// Seed the default unit groups + units (Count/Mass/Volume, incl. PCS) for a tenant.
    /// Entities are added to the context but NOT saved — the caller owns the transaction.
    /// Intended for brand-new tenants that have no unit groups yet; without this a new
    /// tenant cannot create products (there'd be no units to pick).
    /// </summary>
    public static void SeedDefaultUnitGroups(AppDbContext db, Guid tenantId)
    {
        foreach (var seedGroup in DefaultUnitGroups)
        {
            var group = new UnitGroup(Guid.NewGuid(), tenantId, seedGroup.Name);
            db.UnitGroups.Add(group);
            foreach (var (code, name, factor) in seedGroup.Units)
                db.Units.Add(new Unit(Guid.NewGuid(), tenantId, group.Id, code, name, factor));
        }
    }

    private async Task EnsureCatalogSeedAsync(CancellationToken ct)
    {
        var existingGroups = await db.UnitGroups.IgnoreQueryFilters()
            .Where(g => g.TenantId == DemoTenantId)
            .ToDictionaryAsync(g => g.Name, ct);

        var existingUnitCodes = await db.Units.IgnoreQueryFilters()
            .Where(u => u.TenantId == DemoTenantId)
            .Select(u => u.Code)
            .ToListAsync(ct);

        var anySeedAdded = false;

        foreach (var seedGroup in DefaultUnitGroups)
        {
            if (!existingGroups.TryGetValue(seedGroup.Name, out var group))
            {
                group = new UnitGroup(Guid.NewGuid(), DemoTenantId, seedGroup.Name);
                db.UnitGroups.Add(group);
                existingGroups[seedGroup.Name] = group;
                anySeedAdded = true;
            }

            foreach (var (code, name, factor) in seedGroup.Units)
            {
                if (existingUnitCodes.Contains(code)) continue;
                db.Units.Add(new Unit(Guid.NewGuid(), DemoTenantId, group.Id, code, name, factor));
                anySeedAdded = true;
            }
        }

        var hasCategory = await db.Categories.IgnoreQueryFilters()
            .AnyAsync(c => c.TenantId == DemoTenantId, ct);

        Category? burgers = null;
        if (!hasCategory)
        {
            burgers = new Category(Guid.NewGuid(), DemoTenantId, "Burgers", 0);
            db.Categories.Add(burgers);
            anySeedAdded = true;
        }

        if (anySeedAdded) await db.SaveChangesAsync(ct);

        var hasProduct = await db.Products.IgnoreQueryFilters()
            .AnyAsync(p => p.TenantId == DemoTenantId, ct);
        if (!hasProduct)
        {
            burgers ??= await db.Categories.IgnoreQueryFilters()
                .FirstAsync(c => c.TenantId == DemoTenantId, ct);
            var pcs = await db.Units.IgnoreQueryFilters()
                .FirstAsync(u => u.TenantId == DemoTenantId && u.Code == "PCS", ct);

            db.Products.Add(new Product(
                Guid.NewGuid(), DemoTenantId, burgers.Id, pcs.Id,
                "BUR-001", "Classic Beef Burger",
                new Money(750m, "PKR")));
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Seeded demo catalog (unit groups, units, Burgers category, Classic Beef Burger).");
        }
    }

    private async Task EnsureRestaurantSeedAsync(CancellationToken ct)
    {
        var hasFloorPlan = await db.FloorPlans.IgnoreQueryFilters()
            .AnyAsync(p => p.BranchId == DemoBranchId, ct);
        if (hasFloorPlan) return;

        var mainFloor = new FloorPlan(Guid.NewGuid(), DemoTenantId, DemoBranchId, "Main Floor", 0);
        db.FloorPlans.Add(mainFloor);

        for (var i = 1; i <= 4; i++)
        {
            db.RestaurantTables.Add(new RestaurantTable(
                Guid.NewGuid(), DemoTenantId, mainFloor.Id, DemoBranchId,
                code: $"T-{i}", capacity: 4));
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded demo restaurant tables (Main Floor + T-1..T-4).");
    }
}
