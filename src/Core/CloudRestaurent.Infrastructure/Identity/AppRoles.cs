namespace CloudRestaurent.Infrastructure.Identity;

public static class AppRoles
{
    public const string SuperAdmin = "SuperAdmin";
    public const string TenantAdmin = "TenantAdmin";
    public const string BranchManager = "BranchManager";
    public const string Cashier = "Cashier";
    public const string KitchenStaff = "KitchenStaff";
    public const string Waiter = "Waiter";
    public const string InventoryManager = "InventoryManager";
    /// <summary>Takes delivery orders out. Sees and progresses only the deliveries given to them.</summary>
    public const string Rider = "Rider";

    public static readonly string[] All =
    [
        SuperAdmin, TenantAdmin, BranchManager, Cashier,
        KitchenStaff, Waiter, InventoryManager, Rider
    ];
}
