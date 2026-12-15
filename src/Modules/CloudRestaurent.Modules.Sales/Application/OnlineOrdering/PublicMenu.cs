using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Domain.Tenants;
using CloudRestaurent.Modules.Catalog.Domain;
using CloudRestaurent.Modules.Restaurant.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.OnlineOrdering;

// Everything in this file is reached by people who are not signed in. The controller has
// already pinned the tenant from the branch in the link, so the usual tenant filter
// applies; nothing here may trust ICurrentUser or return anything a guest shouldn't see
// (no costs, no stock levels, no internal ids beyond what ordering needs).

public sealed record PublicMenuItemDto(
    Guid Id, string Name, string? Description, string? ImageUrl, decimal Price);

public sealed record PublicMenuCategoryDto(Guid? Id, string Name, IReadOnlyList<PublicMenuItemDto> Items);

public sealed record PublicMenuDto(
    Guid BranchId,
    string BusinessName,
    string BranchName,
    string? Phone,
    string Currency,
    /// <summary>Set when the link was a table's QR code and the table exists.</summary>
    string? TableCode,
    /// <summary>False = the menu is for reading only.</summary>
    bool AcceptsOrders,
    IReadOnlyList<PublicMenuCategoryDto> Categories);

public sealed record GetPublicMenuQuery(Guid BranchId, string? TableCode) : IRequest<PublicMenuDto>;

public sealed class GetPublicMenuHandler(IAppDbContext db, IPriceResolver priceResolver)
    : IRequestHandler<GetPublicMenuQuery, PublicMenuDto>
{
    public async Task<PublicMenuDto> Handle(GetPublicMenuQuery request, CancellationToken ct)
    {
        var branch = await db.Set<Branch>().AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == request.BranchId && b.IsActive, ct)
            ?? throw new NotFoundException("Menu", request.BranchId);
        var company = await db.Set<Company>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == branch.CompanyId, ct)
            ?? throw new NotFoundException("Menu", request.BranchId);

        var table = await PublicMenuReader.FindTableAsync(db, branch.Id, request.TableCode, ct);
        var type = table is null ? OrderType.Takeaway : OrderType.DineIn;
        var items = await PublicMenuReader.LoadItemsAsync(db, priceResolver, branch.Id, type, null, ct);

        var categoryIds = items.Select(i => i.CategoryId).Distinct().ToList();
        var categories = await db.Set<Category>().AsNoTracking()
            .Where(c => categoryIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name, c.DisplayOrder })
            .ToListAsync(ct);

        var grouped = items
            .GroupBy(i => i.CategoryId)
            .Select(g =>
            {
                var c = categories.FirstOrDefault(x => x.Id == g.Key);
                return new
                {
                    Order = c?.DisplayOrder ?? int.MaxValue,
                    Dto = new PublicMenuCategoryDto(
                        c?.Id, c?.Name ?? "Other",
                        g.OrderBy(i => i.Name)
                         .Select(i => new PublicMenuItemDto(i.Id, i.Name, i.Description, i.ImageUrl, i.Price))
                         .ToList())
                };
            })
            .OrderBy(x => x.Order).ThenBy(x => x.Dto.Name)
            .Select(x => x.Dto)
            .ToList();

        var accepts = await db.Set<BusinessSettings>().AsNoTracking()
            .AnyAsync(s => s.OnlineOrderingEnabled, ct);

        return new PublicMenuDto(
            branch.Id, company.Name, branch.Name, branch.PhoneNumber, company.DefaultCurrency,
            table?.Code, accepts, grouped);
    }
}

// ---- A guest sends an order ----

public sealed record GuestOrderLineInput(Guid ProductId, decimal Quantity, string? Notes);

public sealed record SubmitOnlineOrderCommand(
    Guid BranchId,
    string? TableCode,
    /// <summary>Takeaway or Delivery when there is no table; ignored (dine-in) when there is.</summary>
    OrderType Type,
    string GuestName,
    string? Phone,
    string? Address,
    string? Notes,
    IReadOnlyList<GuestOrderLineInput> Lines) : IRequest<OnlineOrderReceiptDto>;

/// <summary>All a guest gets back, and all they can look up afterwards.</summary>
public sealed record OnlineOrderReceiptDto(
    Guid Id, OnlineOrderRequestStatus Status, string StatusName,
    string? OrderNumber, string? RejectionReason, decimal EstimatedTotal, string Currency);

public sealed class SubmitOnlineOrderValidator : AbstractValidator<SubmitOnlineOrderCommand>
{
    public SubmitOnlineOrderValidator()
    {
        RuleFor(x => x.BranchId).NotEmpty();
        RuleFor(x => x.TableCode).MaximumLength(30);
        RuleFor(x => x.Type).IsInEnum();
        RuleFor(x => x.GuestName).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Phone).MaximumLength(30).Matches(@"^[0-9+\-() ]*$")
            .WithMessage("Phone can only contain digits, spaces and + - ( ).");
        RuleFor(x => x.Address).MaximumLength(500);
        RuleFor(x => x.Notes).MaximumLength(300);
        RuleFor(x => x.Lines).NotEmpty().Must(l => l.Count <= 40)
            .WithMessage("An order can have at most 40 different items.");
        RuleForEach(x => x.Lines).ChildRules(l =>
        {
            l.RuleFor(x => x.ProductId).NotEmpty();
            l.RuleFor(x => x.Quantity).InclusiveBetween(1, 50)
                .Must(q => q == decimal.Truncate(q)).WithMessage("Quantity must be a whole number.");
            l.RuleFor(x => x.Notes).MaximumLength(200);
        });
    }
}

public sealed class SubmitOnlineOrderHandler(
    IAppDbContext db, ITenantContext tenantContext, IPriceResolver priceResolver)
    : IRequestHandler<SubmitOnlineOrderCommand, OnlineOrderReceiptDto>
{
    /// <summary>
    /// A branch never holds more than this many unanswered requests. Rate limiting slows
    /// one sender down; this stops many senders burying the staff's queue.
    /// </summary>
    private const int MaxPendingPerBranch = 50;

    public async Task<OnlineOrderReceiptDto> Handle(SubmitOnlineOrderCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new NotFoundException("Menu", request.BranchId);

        var branch = await db.Set<Branch>().AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == request.BranchId && b.IsActive, ct)
            ?? throw new NotFoundException("Menu", request.BranchId);
        var company = await db.Set<Company>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == branch.CompanyId, ct)
            ?? throw new NotFoundException("Menu", request.BranchId);

        if (!await db.Set<BusinessSettings>().AsNoTracking().AnyAsync(s => s.OnlineOrderingEnabled, ct))
            throw new BusinessRuleException("This restaurant isn't taking orders online. Please order with the staff.");

        RestaurantTable? table = null;
        if (!string.IsNullOrWhiteSpace(request.TableCode))
            table = await PublicMenuReader.FindTableAsync(db, branch.Id, request.TableCode, ct)
                ?? throw new BusinessRuleException("That table isn't available. Please ask the staff.");

        var type = table is not null ? OrderType.DineIn : request.Type;
        if (table is null)
        {
            if (type == OrderType.DineIn)
                throw new BusinessRuleException("To order at a table, scan the QR code on the table.");
            if (string.IsNullOrWhiteSpace(request.Phone))
                throw new BusinessRuleException("Please give a phone number so the restaurant can reach you.");
            if (type == OrderType.Delivery && string.IsNullOrWhiteSpace(request.Address))
                throw new BusinessRuleException("Please give the address to deliver to.");
        }

        var pending = await db.Set<OnlineOrderRequest>().AsNoTracking()
            .CountAsync(r => r.BranchId == branch.Id && r.Status == OnlineOrderRequestStatus.Pending, ct);
        if (pending >= MaxPendingPerBranch)
            throw new BusinessRuleException("The restaurant is very busy right now. Please try again in a few minutes.");

        // Same item twice becomes one line; the guest's intent is a quantity.
        var wanted = request.Lines
            .GroupBy(l => l.ProductId)
            .Select(g => new
            {
                ProductId = g.Key,
                Quantity = g.Sum(l => l.Quantity),
                Notes = string.Join("; ", g.Select(l => l.Notes?.Trim()).Where(n => !string.IsNullOrEmpty(n)))
            })
            .ToList();
        if (wanted.Any(w => w.Quantity > 50))
            throw new BusinessRuleException("For more than 50 of one item, please call the restaurant.");

        var menu = (await PublicMenuReader.LoadItemsAsync(
                db, priceResolver, branch.Id, type, wanted.Select(w => w.ProductId).ToList(), ct))
            .ToDictionary(i => i.Id);
        if (wanted.Any(w => !menu.ContainsKey(w.ProductId)))
            throw new BusinessRuleException(
                "Something in your order is no longer on the menu. Please reload the menu and try again.");

        var total = wanted.Sum(w => w.Quantity * menu[w.ProductId].Price);
        var entity = new OnlineOrderRequest(
            Guid.NewGuid(), tenantId, branch.Id, table?.Id, table?.Code, type,
            request.GuestName, request.Phone,
            type == OrderType.Delivery ? request.Address : null, request.Notes,
            company.DefaultCurrency, total);
        db.Set<OnlineOrderRequest>().Add(entity);

        var sort = 0;
        foreach (var w in wanted)
        {
            var item = menu[w.ProductId];
            db.Set<OnlineOrderRequestLine>().Add(new OnlineOrderRequestLine(
                Guid.NewGuid(), tenantId, entity.Id, item.Id, item.Name, w.Quantity, item.Price,
                w.Notes.Length > 200 ? w.Notes[..200] : w.Notes, sort++));
        }

        await db.SaveChangesAsync(ct);
        return PublicMenuReader.Receipt(entity);
    }
}

public sealed record GetOnlineOrderReceiptQuery(Guid Id) : IRequest<OnlineOrderReceiptDto>;

public sealed class GetOnlineOrderReceiptHandler(IAppDbContext db)
    : IRequestHandler<GetOnlineOrderReceiptQuery, OnlineOrderReceiptDto>
{
    public async Task<OnlineOrderReceiptDto> Handle(GetOnlineOrderReceiptQuery request, CancellationToken ct)
    {
        var entity = await db.Set<OnlineOrderRequest>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            ?? throw new NotFoundException("Order request", request.Id);
        return PublicMenuReader.Receipt(entity);
    }
}

internal sealed record MenuItem(
    Guid Id, Guid CategoryId, string Name, string? Description, string? ImageUrl, decimal Price);

internal static class PublicMenuReader
{
    public static OnlineOrderReceiptDto Receipt(OnlineOrderRequest r) => new(
        r.Id, r.Status, r.Status.ToString(), r.OrderNumber, r.RejectionReason, r.EstimatedTotal, r.Currency);

    public static async Task<RestaurantTable?> FindTableAsync(
        IAppDbContext db, Guid branchId, string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var c = code.Trim();
        return await db.Set<RestaurantTable>().AsNoTracking()
            .FirstOrDefaultAsync(t => t.BranchId == branchId && t.Code == c && t.IsActive
                                   && t.Status != TableStatus.OutOfService, ct);
    }

    /// <summary>
    /// What a guest may order at this branch right now, at the price that will ring up:
    /// on sale, active, not 86'd, and sold at this outlet.
    /// </summary>
    public static async Task<List<MenuItem>> LoadItemsAsync(
        IAppDbContext db, IPriceResolver priceResolver, Guid branchId, OrderType type,
        IReadOnlyCollection<Guid>? onlyIds, CancellationToken ct)
    {
        var query = db.Set<Product>().AsNoTracking()
            .Where(p => p.IsActive && p.IsSold && p.IsAvailable)
            .Where(p => p.IsAvailableAtAllBranches
                || db.Set<ProductBranch>().Any(pb => pb.ProductId == p.Id && pb.BranchId == branchId));
        if (onlyIds is not null) query = query.Where(p => onlyIds.Contains(p.Id));

        var rows = await query
            .Select(p => new { p.Id, p.CategoryId, p.Name, p.Description, p.ImageUrl, Base = p.BasePrice.Amount })
            .ToListAsync(ct);

        var resolved = await priceResolver.ResolveManyAsync(
            rows.Select(r => r.Id).ToList(), branchId, DateTime.Now, ct, (int)type);

        return rows.Select(r => new MenuItem(
            r.Id, r.CategoryId, r.Name, r.Description, r.ImageUrl,
            resolved.TryGetValue(r.Id, out var price) ? price.Amount : r.Base)).ToList();
    }
}
