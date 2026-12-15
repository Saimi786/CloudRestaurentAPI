using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Restaurant.Domain;

/// <summary>
/// One item on a kitchen ticket, copied at the moment it was sent: later edits to the order
/// or the menu must not rewrite what the kitchen was told. A negative quantity tells the
/// kitchen to take that many off something it was already asked to make.
/// </summary>
public class KitchenTicketLine : Entity<Guid>, ITenantScoped
{
    public Guid TenantId { get; set; }
    public Guid KitchenTicketId { get; private set; }
    public string ProductName { get; private set; } = null!;
    public decimal Quantity { get; private set; }
    /// <summary>Modifier names, one per line.</summary>
    public string? Modifiers { get; private set; }
    public string? Notes { get; private set; }
    /// <summary>The station that makes it; null when the branch has no stations set up.</summary>
    public Guid? KitchenStationId { get; private set; }

    private KitchenTicketLine() { }

    public KitchenTicketLine(
        Guid id, Guid tenantId, Guid kitchenTicketId, string productName, decimal quantity,
        IEnumerable<string> modifiers, string? notes, Guid? kitchenStationId)
    {
        Id = id;
        TenantId = tenantId;
        KitchenTicketId = kitchenTicketId;
        ProductName = productName;
        Quantity = quantity;
        var joined = string.Join('\n', modifiers);
        Modifiers = joined.Length == 0 ? null : joined;
        Notes = notes;
        KitchenStationId = kitchenStationId;
    }

    public IReadOnlyList<string> ModifierList() =>
        string.IsNullOrEmpty(Modifiers) ? [] : Modifiers.Split('\n');
}
