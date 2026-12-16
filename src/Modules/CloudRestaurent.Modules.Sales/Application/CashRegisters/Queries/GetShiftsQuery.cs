using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Sales.Application.CashRegisters.Dtos;
using CloudRestaurent.Modules.Sales.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Application.CashRegisters.Queries;

public sealed record GetShiftsQuery(Guid? CashRegisterId, ShiftStatus? Status, int Take = 100)
    : IRequest<IReadOnlyList<CashRegisterShiftSummaryDto>>;

public sealed class GetShiftsHandler(
    IAppDbContext db,
    IIdentityService identity,
    ITenantContext tenant)
    : IRequestHandler<GetShiftsQuery, IReadOnlyList<CashRegisterShiftSummaryDto>>
{
    public async Task<IReadOnlyList<CashRegisterShiftSummaryDto>> Handle(GetShiftsQuery request, CancellationToken ct)
    {
        var q = db.Set<CashRegisterShift>().AsNoTracking();
        if (request.CashRegisterId.HasValue) q = q.Where(s => s.CashRegisterId == request.CashRegisterId.Value);
        if (request.Status.HasValue) q = q.Where(s => s.Status == request.Status.Value);

        var rows = await (
            from s in q.OrderByDescending(s => s.OpenedAt).Take(request.Take)
            join r in db.Set<CashRegister>().AsNoTracking() on s.CashRegisterId equals r.Id
            select new
            {
                s.Id, s.CashRegisterId, RegCode = r.Code,
                s.OpenedByUserId, s.OpenedAt, s.ClosedAt,
                s.OpeningAmount, s.DeclaredClosingAmount, s.OverShortAmount,
                s.Status
            }).ToListAsync(ct);

        var nameLookup = await BuildUserNameLookup(identity, tenant, ct);

        return rows.Select(r => new CashRegisterShiftSummaryDto(
            r.Id, r.CashRegisterId, r.RegCode,
            nameLookup.GetValueOrDefault(r.OpenedByUserId, "—"),
            r.OpenedAt, r.ClosedAt,
            r.OpeningAmount, r.DeclaredClosingAmount, r.OverShortAmount,
            r.Status, r.Status.ToString())).ToList();
    }

    internal static async Task<Dictionary<Guid, string>> BuildUserNameLookup(
        IIdentityService identity, ITenantContext tenant, CancellationToken ct)
    {
        if (tenant.TenantId is not { } tid) return new();
        var users = await identity.ListUsersAsync(tid, includeInactive: true, ct);
        return users.ToDictionary(u => u.Id, u => u.FullName);
    }
}

public sealed record GetShiftByIdQuery(Guid Id) : IRequest<CashRegisterShiftDto>;

public sealed class GetShiftByIdHandler(
    IAppDbContext db,
    IIdentityService identity,
    ITenantContext tenant)
    : IRequestHandler<GetShiftByIdQuery, CashRegisterShiftDto>
{
    public async Task<CashRegisterShiftDto> Handle(GetShiftByIdQuery request, CancellationToken ct)
    {
        var s = await db.Set<CashRegisterShift>().AsNoTracking()
            .Include(x => x.Movements)
            .FirstOrDefaultAsync(x => x.Id == request.Id, ct)
            ?? throw new NotFoundException("CashRegisterShift", request.Id);

        var register = await db.Set<CashRegister>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == s.CashRegisterId, ct)
            ?? throw new NotFoundException("CashRegister", s.CashRegisterId);

        var branch = await db.Set<Branch>().AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == s.BranchId, ct);

        var nameLookup = await GetShiftsHandler.BuildUserNameLookup(identity, tenant, ct);

        var movements = s.Movements.OrderBy(m => m.CreatedAt).Select(m =>
            new CashRegisterShiftMovementDto(
                m.Id, m.Type, m.Type.ToString(), m.Amount,
                m.SourceId, m.Reference, m.Notes, m.CreatedAt)).ToList();

        decimal Total(ShiftMovementType t) => s.Movements.Where(m => m.Type == t).Sum(m => m.Amount);

        // A sale movement points at the payment that produced it, and the payment at its
        // order — which is how the drawer's cash is split by order type.
        var paymentIds = s.Movements
            .Where(m => m.Type == ShiftMovementType.Sale && m.SourceId.HasValue)
            .Select(m => m.SourceId!.Value).Distinct().ToList();
        var byType = paymentIds.Count == 0
            ? []
            : (await (
                    from p in db.Set<Payment>().AsNoTracking()
                    join o in db.Set<Order>().AsNoTracking() on p.OrderId equals o.Id
                    where paymentIds.Contains(p.Id)
                    select new { o.Id, o.Type, Amount = p.Amount.Amount })
                .ToListAsync(ct))
                .GroupBy(x => x.Type)
                .OrderBy(g => g.Key)
                .Select(g => new ShiftOrderTypeRow(
                    g.Key, g.Key.ToString(),
                    g.Select(x => x.Id).Distinct().Count(), g.Sum(x => x.Amount)))
                .ToList();

        // A voided order's payment was handed back, so it isn't takings.
        var taken = await (
            from p in db.Set<Payment>().AsNoTracking()
            join o in db.Set<Order>().AsNoTracking() on p.OrderId equals o.Id
            where p.CashRegisterShiftId == s.Id && p.Method != PaymentMethod.Cash && o.Status != OrderStatus.Voided
            select new { p.Method, Amount = p.Amount.Amount }).ToListAsync(ct);
        var from = new DateTimeOffset(DateTime.SpecifyKind(s.OpenedAt, DateTimeKind.Utc));
        var to = s.ClosedAt is { } closed ? new DateTimeOffset(DateTime.SpecifyKind(closed, DateTimeKind.Utc)) : DateTimeOffset.MaxValue;
        var refunded = await db.Set<Refund>().AsNoTracking()
            .Where(r => r.RefundedByUserId == s.OpenedByUserId && r.BranchId == s.BranchId
                     && r.Method != PaymentMethod.Cash && r.RefundedAt >= from && r.RefundedAt <= to)
            .Select(r => new { r.Method, Amount = r.Amount - r.AccountAmount }).ToListAsync(ct);
        var nonCash = taken.Select(x => x.Method).Concat(refunded.Select(x => x.Method)).Distinct().Order()
            .Select(m => new ShiftMethodRow(m, m.ToString(),
                taken.Count(x => x.Method == m),
                taken.Where(x => x.Method == m).Sum(x => x.Amount),
                refunded.Where(x => x.Method == m).Sum(x => x.Amount)))
            .ToList();

        return new CashRegisterShiftDto(
            s.Id, s.CashRegisterId, register.Code, register.Name,
            s.BranchId, branch?.Name ?? "—",
            s.OpenedByUserId, nameLookup.GetValueOrDefault(s.OpenedByUserId, "—"),
            s.OpenedAt, s.OpeningAmount, s.Currency,
            s.ClosedByUserId,
            s.ClosedByUserId.HasValue ? nameLookup.GetValueOrDefault(s.ClosedByUserId.Value) : null,
            s.ClosedAt,
            s.DeclaredClosingAmount, s.ExpectedClosingAmount, s.OverShortAmount,
            s.Notes, s.Status, s.Status.ToString(),
            Total(ShiftMovementType.Sale),
            Total(ShiftMovementType.Refund),
            Total(ShiftMovementType.PaidOut),
            Total(ShiftMovementType.CashIn),
            Total(ShiftMovementType.CashOut),
            movements, byType, nonCash);
    }
}
