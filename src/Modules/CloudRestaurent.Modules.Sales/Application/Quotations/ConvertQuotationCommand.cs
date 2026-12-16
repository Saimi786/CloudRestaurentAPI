using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Modules.Sales.Application.Commands;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Quotations;

/// <summary>
/// Turn an accepted quotation into an open sale, ready to be paid on the till.
///
/// The sale is built through the ordinary order commands rather than by writing order
/// rows directly, so it gets everything a rung-up sale gets — a sale number, the stock
/// check, branch availability, the kitchen ticket — and can't drift from them. The one
/// thing a quotation overrides is price: each line is set to what was quoted, because a
/// quote the till won't honour isn't a quote. Promotions that apply on the day still
/// apply, so the customer never pays more than quoted and may pay less.
/// </summary>
public sealed record ConvertQuotationCommand(Guid Id, OrderType Type = OrderType.Takeaway)
    : IRequest<QuotationConversionDto>, IExclusiveCommand;

public sealed class ConvertQuotationHandler(IAppDbContext db, ICurrentUser currentUser, ISender sender)
    : IRequestHandler<ConvertQuotationCommand, QuotationConversionDto>
{
    public async Task<QuotationConversionDto> Handle(ConvertQuotationCommand request, CancellationToken ct)
    {
        var quotation = await db.Set<Quotation>().FirstOrDefaultAsync(q => q.Id == request.Id, ct)
            ?? throw new NotFoundException("Quotation", request.Id);
        currentUser.EnsureCanAccess(quotation.BranchId);

        if (quotation.Status != QuotationStatus.Open)
            throw new BusinessRuleException(
                $"Quotation {quotation.Number} is already {quotation.Status}.");
        if (quotation.IsExpired(DateOnly.FromDateTime(DateTime.Now)))
            throw new BusinessRuleException(
                $"Quotation {quotation.Number} expired on {quotation.ValidUntil:yyyy-MM-dd}. " +
                "Extend its validity before converting it.");

        var lines = await db.Set<QuotationLine>().AsNoTracking()
            .Where(l => l.QuotationId == quotation.Id)
            .OrderBy(l => l.SortOrder)
            .ToListAsync(ct);
        if (lines.Count == 0)
            throw new BusinessRuleException("This quotation has no lines to sell.");

        // Each order command saves on its own; a failure half-way (a line that would
        // oversell, say) must not leave a part-built sale behind.
        await using var tx = await db.BeginTransactionAsync(ct);

        var order = await sender.Send(new OpenOrderCommand(
            quotation.BranchId, null, quotation.CustomerId, request.Type,
            $"From quotation {quotation.Number}"), ct);

        foreach (var line in lines)
        {
            var known = order.Lines.Select(l => l.Id).ToHashSet();
            order = await sender.Send(new AddOrderLineCommand(
                order.Id, line.ProductId, line.Quantity, line.Notes, [], AlreadyAgreed: true), ct);

            var added = order.Lines.First(l => !known.Contains(l.Id));
            if (added.UnitPriceAmount != line.UnitPrice)
                order = await sender.Send(new OverrideLinePriceCommand(
                    order.Id, added.Id, line.UnitPrice), ct);
        }

        if (quotation.DiscountAmount > 0)
            order = await sender.Send(new SetOrderDiscountCommand(order.Id, quotation.DiscountAmount), ct);

        quotation.MarkConverted(order.Id);
        await db.SaveChangesAsync(ct);

        if (tx is not null) await tx.CommitAsync(ct);

        return new QuotationConversionDto(quotation.Id, order.Id, order.OrderNumber);
    }
}

public sealed record CancelQuotationCommand(Guid Id) : IRequest<QuotationDto>, IExclusiveCommand;

public sealed class CancelQuotationHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<CancelQuotationCommand, QuotationDto>
{
    public async Task<QuotationDto> Handle(CancelQuotationCommand request, CancellationToken ct)
    {
        var quotation = await db.Set<Quotation>().FirstOrDefaultAsync(q => q.Id == request.Id, ct)
            ?? throw new NotFoundException("Quotation", request.Id);
        currentUser.EnsureCanAccess(quotation.BranchId);

        try { quotation.Cancel(); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return await QuotationDtoBuilder.BuildAsync(db, quotation, ct);
    }
}
