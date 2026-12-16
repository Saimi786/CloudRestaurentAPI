using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Sales.Application.Common;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using ProductBranch = CloudRestaurent.Modules.Catalog.Domain.ProductBranch;
using TaxRate = CloudRestaurent.Modules.Tax.Domain.TaxRate;

namespace CloudRestaurent.Modules.Sales.Application.Quotations;

/// <summary>
/// One line of a quotation as entered. <paramref name="UnitPrice"/> is the price being
/// offered; leave it null to quote the product's current price at the branch.
/// </summary>
public sealed record QuotationLineInput(Guid ProductId, decimal Quantity, decimal? UnitPrice, string? Notes);

public sealed record CreateQuotationCommand(
    Guid BranchId,
    Guid? CustomerId,
    DateOnly? ValidUntil,
    string? Notes,
    decimal DiscountAmount,
    IReadOnlyList<QuotationLineInput> Lines) : IRequest<QuotationDto>, IExclusiveCommand;

public sealed record UpdateQuotationCommand(
    Guid Id,
    Guid? CustomerId,
    DateOnly? ValidUntil,
    string? Notes,
    decimal DiscountAmount,
    IReadOnlyList<QuotationLineInput> Lines) : IRequest<QuotationDto>, IExclusiveCommand;

public sealed class QuotationLineInputValidator : AbstractValidator<QuotationLineInput>
{
    public QuotationLineInputValidator()
    {
        RuleFor(x => x.ProductId).NotEmpty();
        RuleFor(x => x.Quantity).GreaterThan(0);
        RuleFor(x => x.UnitPrice).GreaterThanOrEqualTo(0).When(x => x.UnitPrice.HasValue);
        RuleFor(x => x.Notes).MaximumLength(500);
    }
}

public sealed class CreateQuotationValidator : AbstractValidator<CreateQuotationCommand>
{
    public CreateQuotationValidator()
    {
        RuleFor(x => x.BranchId).NotEmpty();
        RuleFor(x => x.Notes).MaximumLength(2000);
        RuleFor(x => x.DiscountAmount).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Lines).NotEmpty().WithMessage("A quotation needs at least one line.");
        RuleForEach(x => x.Lines).SetValidator(new QuotationLineInputValidator());
    }
}

public sealed class UpdateQuotationValidator : AbstractValidator<UpdateQuotationCommand>
{
    public UpdateQuotationValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Notes).MaximumLength(2000);
        RuleFor(x => x.DiscountAmount).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Lines).NotEmpty().WithMessage("A quotation needs at least one line.");
        RuleForEach(x => x.Lines).SetValidator(new QuotationLineInputValidator());
    }
}

public sealed class CreateQuotationHandler(
    IAppDbContext db,
    ITenantContext tenantContext,
    ICurrentUser currentUser,
    IPriceResolver priceResolver,
    IReferenceCounterService referenceCounters)
    : IRequestHandler<CreateQuotationCommand, QuotationDto>
{
    public async Task<QuotationDto> Handle(CreateQuotationCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");
        currentUser.EnsureCanAccess(request.BranchId);

        var branch = await db.Set<Branch>().AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == request.BranchId, ct)
            ?? throw new NotFoundException("Branch", request.BranchId);
        var company = await db.Set<Company>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == branch.CompanyId, ct)
            ?? throw new NotFoundException("Company", branch.CompanyId);

        await QuotationWriter.EnsureCustomerAsync(db, request.CustomerId, ct);

        // Own sequence per branch, branch code in the number — same reasoning as sale numbers.
        var branchTag = string.IsNullOrWhiteSpace(branch.Code)
            ? branch.Id.ToString("N")[..4].ToUpperInvariant()
            : branch.Code.Trim().ToUpperInvariant();
        var number = await referenceCounters.NextAsync(
            tenantId, branch.Id, "Quotation", $"QUO-{branchTag}", ct);

        var quotation = new Quotation(Guid.NewGuid(), tenantId, branch.Id, number, company.DefaultCurrency);
        quotation.SetDetails(request.CustomerId, request.ValidUntil, request.Notes);

        var lines = await QuotationWriter.BuildLinesAsync(
            db, priceResolver, quotation, request.Lines, ct);
        QuotationWriter.ApplyTotals(quotation, lines, request.DiscountAmount, currentUser);

        db.Set<Quotation>().Add(quotation);
        db.Set<QuotationLine>().AddRange(lines);
        await db.SaveChangesAsync(ct);

        return await QuotationDtoBuilder.BuildAsync(db, quotation, ct);
    }
}

public sealed class UpdateQuotationHandler(
    IAppDbContext db, ICurrentUser currentUser, IPriceResolver priceResolver)
    : IRequestHandler<UpdateQuotationCommand, QuotationDto>
{
    public async Task<QuotationDto> Handle(UpdateQuotationCommand request, CancellationToken ct)
    {
        var quotation = await db.Set<Quotation>().FirstOrDefaultAsync(q => q.Id == request.Id, ct)
            ?? throw new NotFoundException("Quotation", request.Id);
        currentUser.EnsureCanAccess(quotation.BranchId);

        if (quotation.Status != QuotationStatus.Open)
            throw new BusinessRuleException(
                $"Quotation {quotation.Number} is {quotation.Status} and can no longer be edited.");

        await QuotationWriter.EnsureCustomerAsync(db, request.CustomerId, ct);
        quotation.SetDetails(request.CustomerId, request.ValidUntil, request.Notes);

        // Lines are replaced wholesale: a quotation is a small document edited as a form,
        // and diffing rows would buy nothing but a way to get the totals wrong.
        var existing = await db.Set<QuotationLine>()
            .Where(l => l.QuotationId == quotation.Id).ToListAsync(ct);
        db.Set<QuotationLine>().RemoveRange(existing);

        var lines = await QuotationWriter.BuildLinesAsync(
            db, priceResolver, quotation, request.Lines, ct);
        QuotationWriter.ApplyTotals(quotation, lines, request.DiscountAmount, currentUser);

        db.Set<QuotationLine>().AddRange(lines);
        await db.SaveChangesAsync(ct);

        return await QuotationDtoBuilder.BuildAsync(db, quotation, ct);
    }
}

/// <summary>The parts of saving a quotation that create and update share.</summary>
internal static class QuotationWriter
{
    public static async Task EnsureCustomerAsync(IAppDbContext db, Guid? customerId, CancellationToken ct)
    {
        if (customerId is { } cid &&
            !await db.Set<Customer>().AsNoTracking().AnyAsync(c => c.Id == cid && c.IsActive, ct))
            throw new NotFoundException("Customer", cid);
    }

    public static async Task<List<QuotationLine>> BuildLinesAsync(
        IAppDbContext db, IPriceResolver priceResolver, Quotation quotation,
        IReadOnlyList<QuotationLineInput> inputs, CancellationToken ct)
    {
        var productIds = inputs.Select(i => i.ProductId).Distinct().ToList();
        var products = await db.Set<Product>().AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        var missing = productIds.Where(id => !products.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new NotFoundException("Product", string.Join(", ", missing));

        // Quoting something the branch can't sell only postpones the refusal to the day
        // the customer comes back to buy it.
        var restricted = products.Values.Where(p => !p.IsAvailableAtAllBranches).Select(p => p.Id).ToList();
        if (restricted.Count > 0)
        {
            var soldHere = await db.Set<ProductBranch>().AsNoTracking()
                .Where(pb => pb.BranchId == quotation.BranchId && restricted.Contains(pb.ProductId))
                .Select(pb => pb.ProductId)
                .ToListAsync(ct);
            var notSold = restricted.Except(soldHere).Select(id => products[id].Name).ToList();
            if (notSold.Count > 0)
                throw new BusinessRuleException(
                    $"Not sold at this branch: {string.Join(", ", notSold)}.");
        }

        var taxRates = await db.Set<TaxRate>().AsNoTracking()
            .Where(t => t.IsActive).ToListAsync(ct);
        var defaultRate = taxRates.FirstOrDefault(t => t.IsDefault);

        // Only needed for lines that didn't state a price.
        var unpriced = inputs.Where(i => i.UnitPrice is null).Select(i => i.ProductId).Distinct().ToList();
        var resolved = unpriced.Count == 0
            ? new Dictionary<Guid, ResolvedPrice>()
            : new Dictionary<Guid, ResolvedPrice>(
                await priceResolver.ResolveManyAsync(unpriced, quotation.BranchId, DateTime.Now, ct));

        var lines = new List<QuotationLine>(inputs.Count);
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            var product = products[input.ProductId];
            if (!product.IsActive)
                throw new BusinessRuleException($"Product '{product.Name}' is inactive.");
            if (product.BasePrice.Currency != quotation.Currency)
                throw new BusinessRuleException(
                    $"'{product.Name}' is priced in {product.BasePrice.Currency}, " +
                    $"but this quotation is in {quotation.Currency}.");

            // ResolveManyAsync only returns products with a winning rule; the rest are at base price.
            var unitPrice = input.UnitPrice
                ?? (resolved.TryGetValue(product.Id, out var r) ? r.Amount : product.BasePrice.Amount);

            // Same precedence as a sale line: the product's own rate, else the tenant default.
            TaxRate? rate = null;
            if (product.IsTaxable)
            {
                rate = product.TaxRateId is { } rid ? taxRates.FirstOrDefault(t => t.Id == rid) : null;
                rate ??= defaultRate;
            }

            lines.Add(new QuotationLine(
                Guid.NewGuid(), quotation.Id, i,
                product.Id, product.Sku ?? "", product.Name,
                input.Quantity, unitPrice,
                rate?.Id, rate?.Percentage ?? 0m, input.Notes));
        }
        return lines;
    }

    public static void ApplyTotals(
        Quotation quotation, List<QuotationLine> lines, decimal discountAmount, ICurrentUser currentUser)
    {
        var preDiscount = lines.Sum(l => l.LineGrandTotal);

        // The discount cap is the same one the till enforces — a quotation mustn't be the
        // way around it, since converting carries the discount onto the sale.
        if (currentUser.MaxDiscountPercent is { } cap && preDiscount > 0)
        {
            var percent = discountAmount / preDiscount * 100m;
            if (percent > cap)
                throw new ForbiddenException(
                    $"Discount {percent:0.##}% exceeds your maximum of {cap:0.##}%. " +
                    "Ask a manager to apply this discount.");
        }

        try { quotation.SetTotals(lines, discountAmount); }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }
    }
}
