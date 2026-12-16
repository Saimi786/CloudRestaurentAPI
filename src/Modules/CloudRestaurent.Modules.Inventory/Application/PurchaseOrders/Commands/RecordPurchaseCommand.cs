using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Application.Payments;
using CloudRestaurent.Modules.Inventory.Application.PurchaseOrders.Dtos;
using FluentValidation;
using MediatR;

namespace CloudRestaurent.Modules.Inventory.Application.PurchaseOrders.Commands;

/// <summary>
/// How much of the purchase lifecycle to run in this one request.
/// </summary>
public enum PurchaseRecordMode
{
    /// <summary>Raise the order only — the goods are coming later. Leaves it as a draft.</summary>
    Ordered = 0,

    /// <summary>
    /// The goods are already here. Sends and fully receives the order in one go, which
    /// moves stock, raises the supplier bill and posts the goods receipt to the ledger.
    /// </summary>
    Received = 1
}

/// <summary>
/// Record a purchase in a single action.
///
/// The staged flow (raise → send → receive → pay, a screen each) is right for stock
/// ordered against a lead time, but it's three extra screens for the everyday case: a
/// cash-and-carry run where the goods and the invoice are already on the counter. This
/// composes the existing, individually-tested handlers so one form can do the lot.
/// </summary>
public sealed record RecordPurchaseCommand(
    Guid BranchId,
    Guid SupplierId,
    DateOnly? ExpectedDate,
    string Currency,
    string? Notes,
    IReadOnlyList<PurchaseOrderLineInput> Lines,
    PurchaseRecordMode Mode,
    // Only meaningful when Mode = Received.
    string? SupplierBillReference,
    DateOnly? BillDate,
    DateOnly? DueDate,
    // Optional payment taken at the same time.
    decimal? PayNowAmount,
    ContactPaymentMethod? PayMethod,
    string? PayReference) : IRequest<PurchaseOrderDto>, IExclusiveCommand;

public sealed class RecordPurchaseValidator : AbstractValidator<RecordPurchaseCommand>
{
    public RecordPurchaseValidator()
    {
        RuleFor(x => x.BranchId).NotEmpty();
        RuleFor(x => x.SupplierId).NotEmpty();
        RuleFor(x => x.Currency).NotEmpty().Length(3);
        RuleFor(x => x.Lines).NotEmpty().WithMessage("Add at least one item.");
        RuleFor(x => x.Mode).IsInEnum();
        RuleFor(x => x.SupplierBillReference).MaximumLength(60);
        RuleFor(x => x.PayReference).MaximumLength(120);

        RuleFor(x => x.PayNowAmount)
            .GreaterThan(0).When(x => x.PayNowAmount.HasValue)
            .WithMessage("Payment amount must be greater than zero.");

        // Nothing exists to pay against until a bill has been raised.
        RuleFor(x => x.PayNowAmount)
            .Must(_ => false)
            .When(x => x.PayNowAmount > 0 && x.Mode != PurchaseRecordMode.Received)
            .WithMessage("A payment can only be taken on a purchase that is received now — " +
                         "an order that hasn't arrived has no bill to pay.");
    }
}

public sealed class RecordPurchaseHandler(IMediator mediator, IAppDbContext db)
    : IRequestHandler<RecordPurchaseCommand, PurchaseOrderDto>
{
    public async Task<PurchaseOrderDto> Handle(RecordPurchaseCommand request, CancellationToken ct)
    {
        // One user action, one atomic unit: stock, bill, ledger and payment either all
        // land or none do.
        await using var tx = await db.BeginTransactionAsync(ct);

        var po = await mediator.Send(new CreatePurchaseOrderCommand(
            request.BranchId, request.SupplierId, request.ExpectedDate,
            request.Currency, request.Notes, request.Lines), ct);

        if (request.Mode == PurchaseRecordMode.Received)
        {
            // Receiving is only legal from Sent, and an order whose goods are already
            // here was, in effect, sent.
            await mediator.Send(new SendPurchaseOrderCommand(po.Id), ct);

            po = await mediator.Send(new ReceivePurchaseOrderCommand(
                po.Id,
                request.SupplierBillReference,
                request.BillDate,
                request.DueDate,
                po.Lines.Select(l => new ReceiveLineInput(l.Id, l.OrderedQuantity)).ToList()), ct);

            // Republish shelf prices the buyer set while keying the costs.
            await ApplyNewSellingPricesAsync(mediator, request.Lines, ct);

            if (request.PayNowAmount is > 0)
            {
                await mediator.Send(new RecordSupplierPaymentCommand(
                    request.SupplierId,
                    request.PayNowAmount.Value,
                    request.PayMethod ?? ContactPaymentMethod.Cash,
                    request.PayReference,
                    request.BillDate,
                    null,
                    // Oldest bill first, which is the one just raised unless the supplier
                    // was already owed for something earlier — settling that first is the
                    // correct accounting behaviour either way.
                    null), ct);
            }
        }

        if (tx is not null) await tx.CommitAsync(ct);

        return await mediator.Send(new Queries.GetPurchaseOrderByIdQuery(po.Id), ct);
    }

    /// <summary>
    /// Push any new shelf prices onto the products. Goes through the existing repricing
    /// command so the write takes one path whatever set it off. Cost is not touched here:
    /// receiving the goods has already averaged it in.
    /// </summary>
    private static async Task ApplyNewSellingPricesAsync(
        IMediator mediator, IReadOnlyList<PurchaseOrderLineInput> lines, CancellationToken ct)
    {
        foreach (var line in lines)
        {
            if (line.NewSellingPrice is not { } price || price <= 0) continue;
            await mediator.Send(new CloudRestaurent.Modules.Catalog.Application.Products.Commands
                .SetProductPriceCommand(line.ProductId, price, null), ct);
        }
    }
}
