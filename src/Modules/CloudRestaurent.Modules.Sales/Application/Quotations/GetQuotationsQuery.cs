using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Contacts.Domain;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.Quotations;

public sealed record GetQuotationsQuery(
    Guid? BranchId = null,
    QuotationStatus? Status = null,
    Guid? CustomerId = null,
    int Limit = 200) : IRequest<IReadOnlyList<QuotationSummaryDto>>;

public sealed class GetQuotationsHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetQuotationsQuery, IReadOnlyList<QuotationSummaryDto>>
{
    public async Task<IReadOnlyList<QuotationSummaryDto>> Handle(GetQuotationsQuery request, CancellationToken ct)
    {
        var query = db.Set<Quotation>().AsNoTracking();
        if (request.BranchId is { } b)
        {
            currentUser.EnsureCanAccess(b);
            query = query.Where(q => q.BranchId == b);
        }
        else if (!currentUser.CanAccessAllBranches)
        {
            var allowed = currentUser.BranchIds;
            query = query.Where(q => allowed.Contains(q.BranchId));
        }
        if (request.Status is { } s) query = query.Where(q => q.Status == s);
        if (request.CustomerId is { } c) query = query.Where(q => q.CustomerId == c);

        var today = DateOnly.FromDateTime(DateTime.Now);
        var limit = Math.Clamp(request.Limit, 1, 500);

        var rows = await (
            from q in query
            join br in db.Set<Branch>().AsNoTracking() on q.BranchId equals br.Id
            join cust in db.Set<Customer>().AsNoTracking() on q.CustomerId equals cust.Id into cs
            from cust in cs.DefaultIfEmpty()
            orderby q.CreatedAt descending
            select new
            {
                q.Id, q.Number, q.BranchId, BranchName = br.Name,
                CustomerName = cust != null ? cust.FullName : null,
                q.Status, q.Currency, q.ValidUntil, q.GrandTotalAmount,
                q.ConvertedOrderId, q.CreatedAt,
                LineCount = db.Set<QuotationLine>().Count(l => l.QuotationId == q.Id)
            }).Take(limit).ToListAsync(ct);

        return rows.Select(r => new QuotationSummaryDto(
            r.Id, r.Number, r.BranchId, r.BranchName, r.CustomerName,
            r.Status, r.Status.ToString(),
            r.Status == QuotationStatus.Open && r.ValidUntil is { } until && until < today,
            r.Currency, r.ValidUntil, r.LineCount, r.GrandTotalAmount,
            r.ConvertedOrderId, r.CreatedAt)).ToList();
    }
}

public sealed record GetQuotationByIdQuery(Guid Id) : IRequest<QuotationDto>;

public sealed class GetQuotationByIdHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetQuotationByIdQuery, QuotationDto>
{
    public async Task<QuotationDto> Handle(GetQuotationByIdQuery request, CancellationToken ct)
    {
        var quotation = await db.Set<Quotation>().AsNoTracking()
            .FirstOrDefaultAsync(q => q.Id == request.Id, ct)
            ?? throw new NotFoundException("Quotation", request.Id);
        currentUser.EnsureCanAccess(quotation.BranchId);
        return await QuotationDtoBuilder.BuildAsync(db, quotation, ct);
    }
}
