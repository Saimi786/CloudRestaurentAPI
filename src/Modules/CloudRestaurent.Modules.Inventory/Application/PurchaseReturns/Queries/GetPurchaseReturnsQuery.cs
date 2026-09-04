using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Inventory.Application.PurchaseReturns.Dtos;
using CloudRestaurent.Modules.Inventory.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Product = CloudRestaurent.Modules.Catalog.Domain.Product;
using Unit = CloudRestaurent.Modules.Catalog.Domain.Unit;

namespace CloudRestaurent.Modules.Inventory.Application.PurchaseReturns.Queries;

public sealed record GetPurchaseReturnsQuery(
    Guid? BranchId = null,
    Guid? SupplierId = null,
    DateOnly? From = null,
    DateOnly? To = null,
    int Take = 200) : IRequest<IReadOnlyList<PurchaseReturnListItemDto>>;

public sealed class GetPurchaseReturnsHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetPurchaseReturnsQuery, IReadOnlyList<PurchaseReturnListItemDto>>
{
    public async Task<IReadOnlyList<PurchaseReturnListItemDto>> Handle(
        GetPurchaseReturnsQuery request, CancellationToken ct)
    {
        var query = db.Set<PurchaseReturn>().AsNoTracking();

        // Same branch rules as the rest of inventory: your outlets only, and asking for
        // someone else's is refused rather than silently returning nothing.
        if (request.BranchId is { } branchId)
        {
            currentUser.EnsureCanAccess(branchId);
            query = query.Where(r => r.BranchId == branchId);
        }
        else if (!currentUser.CanAccessAllBranches)
        {
            var allowed = currentUser.BranchIds;
            query = query.Where(r => allowed.Contains(r.BranchId));
        }

        if (request.SupplierId is { } supplierId)
            query = query.Where(r => r.SupplierId == supplierId);
        if (request.From is { } from)
            query = query.Where(r => r.ReturnedOn >= from);
        if (request.To is { } to)
            query = query.Where(r => r.ReturnedOn <= to);

        return await (
            from r in query
            join b in db.Set<Branch>().AsNoTracking() on r.BranchId equals b.Id
            join c in db.Set<Customer>().AsNoTracking() on r.SupplierId equals c.Id
            orderby r.ReturnedOn descending, r.Number descending
            select new PurchaseReturnListItemDto(
                r.Id, r.Number, r.BranchId, b.Name, r.SupplierId,
                c.SupplierBusinessName ?? c.FullName,
                r.ReturnedOn, r.Currency, r.Reference, r.Reason,
                r.TotalAmount,
                r.TotalAmount - r.AllocatedAmount < 0 ? 0 : r.TotalAmount - r.AllocatedAmount,
                r.Lines.Count))
            .Take(Math.Clamp(request.Take, 1, 500))
            .ToListAsync(ct);
    }
}

public sealed record GetPurchaseReturnByIdQuery(Guid Id) : IRequest<PurchaseReturnDto>;

public sealed class GetPurchaseReturnByIdHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetPurchaseReturnByIdQuery, PurchaseReturnDto>
{
    public async Task<PurchaseReturnDto> Handle(GetPurchaseReturnByIdQuery request, CancellationToken ct)
    {
        var ret = await db.Set<PurchaseReturn>().AsNoTracking()
            .Include(r => r.Lines)
            .FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            ?? throw new NotFoundException("PurchaseReturn", request.Id);

        currentUser.EnsureCanAccess(ret.BranchId);

        var supplier = await db.Set<Customer>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == ret.SupplierId, ct)
            ?? throw new NotFoundException("Supplier", ret.SupplierId);

        var branchName = await db.Set<Branch>().AsNoTracking()
            .Where(b => b.Id == ret.BranchId).Select(b => b.Name).FirstOrDefaultAsync(ct) ?? "";

        var productIds = ret.Lines.Select(l => l.ProductId).Distinct().ToList();
        var products = await db.Set<Product>().AsNoTracking()
            .Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);

        var unitIds = ret.Lines.Select(l => l.UnitId).Distinct().ToList();
        var units = await db.Set<Unit>().AsNoTracking()
            .Where(u => unitIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, ct);

        return PurchaseReturnDto.From(ret, supplier, branchName, products, units);
    }
}
