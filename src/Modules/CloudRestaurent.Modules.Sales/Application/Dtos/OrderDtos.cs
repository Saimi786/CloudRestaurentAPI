using CloudRestaurent.Modules.Sales.Domain;

namespace CloudRestaurent.Modules.Sales.Application.Dtos;

public sealed record OrderLineModifierDto(
    Guid Id,
    Guid ModifierId,
    string Name,
    decimal PriceAdjustmentAmount);

public sealed record OrderLineDto(
    Guid Id,
    Guid ProductId,
    string ProductSku,
    string ProductName,
    decimal Quantity,
    decimal UnitPriceAmount,
    string Currency,
    string? Notes,
    decimal Subtotal,
    Guid? TaxRateId,
    decimal TaxRatePercentage,
    decimal TaxAmount,
    decimal LineGrandTotal,
    IReadOnlyList<OrderLineModifierDto> Modifiers,
    /// <summary>How many the kitchen has already been sent; the rest is waiting to go.</summary>
    decimal KitchenSentQuantity = 0);

public sealed record PaymentDto(
    Guid Id,
    PaymentMethod Method,
    string MethodName,
    decimal Amount,
    string Currency,
    string? Reference,
    DateTimeOffset PaidAt);

public sealed record OrderPromotionDto(
    Guid Id,
    Guid SourceGroupId,
    string Name,
    string? Description,
    decimal Amount);

public sealed record OrderDto(
    Guid Id,
    string? OrderNumber,
    Guid BranchId,
    string BranchName,
    Guid? TableId,
    string? TableCode,
    Guid? CustomerId,
    string? CustomerName,
    OrderType Type,
    string TypeName,
    OrderStatus Status,
    string StatusName,
    string Currency,
    string? Notes,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt,
    decimal SubtotalAmount,
    decimal TaxAmount,
    decimal DiscountAmount,
    decimal PromotionDiscountAmount,
    decimal GrandTotalAmount,
    decimal PaidTotal,
    decimal Balance,
    /// <summary>True when the ticket closed with money owing, on the customer's account.</summary>
    bool IsCreditSale,
    int RewardPointsEarned,
    int RewardPointsRedeemed,
    decimal RewardPointsRedeemedAmount,
    IReadOnlyList<OrderLineDto> Lines,
    IReadOnlyList<PaymentDto> Payments,
    IReadOnlyList<OrderPromotionDto> Promotions,
    /// <summary>Set while the ticket is deliberately held at the till; null otherwise.</summary>
    DateTimeOffset? HeldAt = null,
    string? HoldNote = null,
    Guid? ServiceStaffId = null,
    string? ServiceStaffName = null,
    /// <summary>Where a delivery order is going. Null until an address is recorded.</summary>
    OrderDeliveryDto? Delivery = null,
    /// <summary>
    /// True when the kitchen is owed a slip no till has printed yet — an item taken off after
    /// it was sent, or an online order accepted elsewhere.
    /// </summary>
    bool KitchenSlipPending = false);

public sealed record OrderDeliveryDto(
    Guid Id, string Address, string? ContactName, string? ContactPhone, string? Notes,
    DeliveryStatus Status, string StatusName, string? RiderName);

/// <summary>Someone who can be put down as having served an order.</summary>
public sealed record ServiceStaffDto(Guid Id, string FullName, IReadOnlyList<string> Roles);

public sealed record OrderSummaryDto(
    Guid Id,
    string? OrderNumber,
    Guid BranchId,
    string BranchName,
    string? TableCode,
    string? CustomerName,
    OrderType Type,
    string TypeName,
    OrderStatus Status,
    string StatusName,
    string Currency,
    int LineCount,
    decimal SubtotalAmount,
    decimal TaxAmount,
    decimal DiscountAmount,
    decimal GrandTotalAmount,
    decimal Balance,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt,
    DateTimeOffset? HeldAt = null,
    string? HoldNote = null,
    string? ServiceStaffName = null);

public sealed record AddOrderLineModifierInput(Guid ModifierId);
