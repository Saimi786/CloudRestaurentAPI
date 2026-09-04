using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Domain;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Inventory.Application.PurchaseReturns.Dtos;

public sealed record PurchaseReturnLineDto(
    Guid Id,
    Guid ProductId,
    string ProductName,
    string? ProductSku,
    Guid UnitId,
    string UnitCode,
    decimal Quantity,
    decimal QuantityInProductUnit,
    decimal UnitCost,
    decimal LineTotal);

public sealed record PurchaseReturnDto(
    Guid Id,
    string Number,
    Guid BranchId,
    string BranchName,
    Guid SupplierId,
    string SupplierName,
    Guid? PurchaseOrderId,
    DateOnly ReturnedOn,
    string Currency,
    string? Reference,
    string? Reason,
    decimal TotalAmount,
    /// <summary>Value absorbed by the supplier's open bills.</summary>
    decimal AllocatedAmount,
    /// <summary>Credit the supplier still owes us that no open bill could absorb.</summary>
    decimal UnallocatedAmount,
    IReadOnlyList<PurchaseReturnLineDto> Lines)
{
    public static PurchaseReturnDto From(
        PurchaseReturn ret,
        Customer supplier,
        string branchName,
        IReadOnlyDictionary<Guid, Product> products,
        IReadOnlyDictionary<Guid, Unit> units) =>
        new(ret.Id, ret.Number, ret.BranchId, branchName,
            ret.SupplierId, supplier.SupplierBusinessName ?? supplier.FullName,
            ret.PurchaseOrderId, ret.ReturnedOn, ret.Currency, ret.Reference, ret.Reason,
            ret.TotalAmount, ret.AllocatedAmount, ret.UnallocatedAmount(),
            ret.Lines.Select(l => new PurchaseReturnLineDto(
                l.Id, l.ProductId,
                products.TryGetValue(l.ProductId, out var p) ? p.Name : "",
                products.TryGetValue(l.ProductId, out var p2) ? p2.Sku : null,
                l.UnitId,
                units.TryGetValue(l.UnitId, out var u) ? u.Code : "",
                l.Quantity, l.QuantityInProductUnit, l.UnitCost, l.LineTotal)).ToList());
}

/// <summary>Row shape for the returns list — totals without dragging every line along.</summary>
public sealed record PurchaseReturnListItemDto(
    Guid Id,
    string Number,
    Guid BranchId,
    string BranchName,
    Guid SupplierId,
    string SupplierName,
    DateOnly ReturnedOn,
    string Currency,
    string? Reference,
    string? Reason,
    decimal TotalAmount,
    decimal UnallocatedAmount,
    int LineCount);
