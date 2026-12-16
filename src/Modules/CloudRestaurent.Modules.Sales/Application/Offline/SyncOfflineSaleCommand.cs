using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Commands;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Offline;

public sealed record OfflineSaleLine(
    Guid ProductId, decimal Quantity,
    /// <summary>What the till charged. Honoured even if the price has changed since.</summary>
    decimal UnitPrice,
    string? Notes, IReadOnlyList<Guid>? ModifierIds);

public sealed record OfflineSalePayment(PaymentMethod Method, decimal Amount, string? Reference);

/// <summary>
/// A sale rung up on a till that had no connection, sent when it came back.
///
/// The rules, in order of importance:
///   1. Never twice. <paramref name="ClientSaleId"/> is stored on the order, so a retry
///      returns the order made the first time.
///   2. The customer has already paid and left. Each line keeps the price the till charged,
///      and every payment is recorded as taken.
///   3. The server still decides stock, tax and promotions. If that leaves the order
///      under-paid it stays open and is flagged for a person to settle — nothing is
///      silently adjusted. If the sale can't be built at all (a product has since been
///      removed, say) the whole thing is refused and stays on the till, flagged.
/// </summary>
public sealed record SyncOfflineSaleCommand(
    Guid ClientSaleId,
    Guid BranchId,
    OrderType Type,
    Guid? TableId,
    Guid? CustomerId,
    string? Notes,
    DateTimeOffset SoldAt,
    IReadOnlyList<OfflineSaleLine> Lines,
    IReadOnlyList<OfflineSalePayment>? Payments,
    /// <summary>False for a ticket that was still open on the till when it reconnected.</summary>
    bool Completed = true) : IRequest<OfflineSaleResultDto>, IExclusiveCommand;

public sealed record OfflineSaleResultDto(
    Guid ClientSaleId, Guid OrderId, string? OrderNumber,
    OrderStatus Status, string StatusName,
    decimal Total, decimal Paid,
    /// <summary>True when the order could not be closed as rung up and someone must look at it.</summary>
    bool NeedsReview, string? Message,
    /// <summary>True when this sale had already been received.</summary>
    bool AlreadySynced);

public sealed class SyncOfflineSaleValidator : AbstractValidator<SyncOfflineSaleCommand>
{
    public SyncOfflineSaleValidator()
    {
        RuleFor(x => x.ClientSaleId).NotEmpty();
        RuleFor(x => x.BranchId).NotEmpty();
        RuleFor(x => x.Type).IsInEnum();
        RuleFor(x => x.Notes).MaximumLength(300);
        RuleFor(x => x.Lines).NotEmpty().Must(l => l.Count <= 200);
        RuleForEach(x => x.Lines).ChildRules(l =>
        {
            l.RuleFor(x => x.ProductId).NotEmpty();
            l.RuleFor(x => x.Quantity).GreaterThan(0);
            l.RuleFor(x => x.UnitPrice).GreaterThanOrEqualTo(0);
            l.RuleFor(x => x.Notes).MaximumLength(500);
        });
        RuleForEach(x => x.Payments).ChildRules(p =>
        {
            p.RuleFor(x => x.Method).IsInEnum();
            p.RuleFor(x => x.Amount).GreaterThan(0);
            p.RuleFor(x => x.Reference).MaximumLength(100);
        });
    }
}

public sealed class SyncOfflineSaleHandler(IAppDbContext db, ICurrentUser currentUser, ISender sender)
    : IRequestHandler<SyncOfflineSaleCommand, OfflineSaleResultDto>
{
    public async Task<OfflineSaleResultDto> Handle(SyncOfflineSaleCommand request, CancellationToken ct)
    {
        currentUser.EnsureCanAccess(request.BranchId);
        var reference = request.ClientSaleId.ToString("N");

        var existing = await db.Set<Order>().AsNoTracking()
            .FirstOrDefaultAsync(o => o.ClientReference == reference, ct);
        if (existing is not null)
            return await ResultAsync(request.ClientSaleId, existing, needsReview: false, null, alreadySynced: true, ct);

        // Built from the ordinary order commands so an offline sale gets what any sale
        // gets (number, stock, tax, kitchen ticket, drawer movement) — and all or nothing.
        await using var tx = await db.BeginTransactionAsync(ct);

        var sold = request.SoldAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var note = string.IsNullOrWhiteSpace(request.Notes)
            ? $"Offline sale, rung up {sold}"
            : $"Offline sale, rung up {sold}. {request.Notes.Trim()}";

        var dto = await sender.Send(new OpenOrderCommand(
            request.BranchId, request.TableId, request.CustomerId, request.Type, note, ShareTable: true), ct);

        var order = await db.Set<Order>().FirstAsync(o => o.Id == dto.Id, ct);
        order.SetClientReference(reference);
        await db.SaveChangesAsync(ct);

        foreach (var line in request.Lines)
        {
            var known = dto.Lines.Select(l => l.Id).ToHashSet();
            dto = await sender.Send(new AddOrderLineCommand(
                dto.Id, line.ProductId, line.Quantity, line.Notes, line.ModifierIds ?? [], AlreadyAgreed: true), ct);

            var added = dto.Lines.First(l => !known.Contains(l.Id));
            if (added.UnitPriceAmount != line.UnitPrice)
                dto = await sender.Send(new OverrideLinePriceCommand(dto.Id, added.Id, line.UnitPrice), ct);
        }

        // This sale already happened: the kitchen made it from the till's own slip. Record
        // it as sent so nothing turns up on the kitchen's screen hours later.
        foreach (var syncedLine in await db.Set<OrderLine>().Where(l => l.OrderId == dto.Id).ToListAsync(ct))
            syncedLine.MarkSentToKitchen();
        await db.SaveChangesAsync(ct);

        foreach (var p in request.Payments ?? [])
            dto = await sender.Send(new AddPaymentCommand(dto.Id, p.Method, p.Amount, p.Reference), ct);

        var needsReview = false;
        string? message = null;
        if (request.Completed)
        {
            if (dto.PaidTotal + 0.0001m >= dto.GrandTotalAmount)
            {
                dto = await sender.Send(new CloseOrderCommand(dto.Id), ct);
                if (dto.PaidTotal - dto.GrandTotalAmount > 0.0001m)
                {
                    needsReview = true;
                    message = $"Customer paid {dto.PaidTotal:0.00} but the total came to {dto.GrandTotalAmount:0.00} " +
                              "(a promotion or price change applied). The sale is closed; the difference may be owed back.";
                }
            }
            else
            {
                needsReview = true;
                message = $"Paid {dto.PaidTotal:0.00} of {dto.GrandTotalAmount:0.00}. " +
                          "The total differs from what the till charged, so the order was left open to settle.";
            }
        }

        // The cash went into a drawer when the sale was rung up, but it is only counted
        // against whichever shift is open now. If that isn't the shift it was taken in,
        // say so: otherwise one drawer count is over and another short with no trace why.
        var cash = (request.Payments ?? []).Where(p => p.Method == PaymentMethod.Cash).Sum(p => p.Amount);
        if (cash > 0 && currentUser.UserId is { } userId)
        {
            var shiftOpenedAt = await db.Set<CashRegisterShift>().AsNoTracking()
                .Where(s => s.Status == ShiftStatus.Open && s.OpenedByUserId == userId && s.BranchId == request.BranchId)
                .Select(s => (DateTime?)s.OpenedAt)
                .FirstOrDefaultAsync(ct);
            string? drawer = null;
            if (shiftOpenedAt is null)
                drawer = $"Cash {cash:0.00} was not counted in any shift: none was open when this sale reached the server. " +
                         "The shift it was taken in will have shown that much over.";
            else if (DateTime.SpecifyKind(shiftOpenedAt.Value, DateTimeKind.Utc) > request.SoldAt.UtcDateTime)
                drawer = $"Cash {cash:0.00} was counted in the shift open now, but the sale was rung up before that shift " +
                         "started. The earlier shift will have shown that much over and this one will show it short.";
            if (drawer is not null)
            {
                needsReview = true;
                message = message is null ? drawer : $"{message} {drawer}";
            }
        }

        if (tx is not null) await tx.CommitAsync(ct);

        order = await db.Set<Order>().AsNoTracking().FirstAsync(o => o.Id == dto.Id, ct);
        return await ResultAsync(request.ClientSaleId, order, needsReview, message, alreadySynced: false, ct);
    }

    private async Task<OfflineSaleResultDto> ResultAsync(
        Guid clientSaleId, Order order, bool needsReview, string? message, bool alreadySynced, CancellationToken ct)
    {
        var paid = await db.Set<Payment>().AsNoTracking()
            .Where(p => p.OrderId == order.Id).SumAsync(p => (decimal?)p.Amount.Amount, ct) ?? 0m;
        return new OfflineSaleResultDto(
            clientSaleId, order.Id, order.OrderNumber, order.Status, order.Status.ToString(),
            order.GrandTotalAmount, paid, needsReview, message, alreadySynced);
    }
}
