using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Application.Common.Exceptions;
using CloudRestaurent.Domain.Companies;
using CloudRestaurent.Modules.Restaurant.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Restaurant.Application.Reservations;

public sealed record ReservationDto(
    Guid Id,
    Guid BranchId,
    Guid? TableId,
    string? TableCode,
    Guid? CustomerId,
    string GuestName,
    string? Phone,
    int PartySize,
    DateTimeOffset ReservedFor,
    int DurationMinutes,
    DateTimeOffset EndsAt,
    ReservationStatus Status,
    string StatusName,
    string? Notes,
    DateTimeOffset? SeatedAt);

// ---- Queries ----

/// <summary>Bookings at a branch whose start falls in [From, To), earliest first.</summary>
public sealed record GetReservationsQuery(
    Guid BranchId, DateTimeOffset From, DateTimeOffset To, ReservationStatus? Status = null)
    : IRequest<IReadOnlyList<ReservationDto>>;

public sealed class GetReservationsHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<GetReservationsQuery, IReadOnlyList<ReservationDto>>
{
    public async Task<IReadOnlyList<ReservationDto>> Handle(GetReservationsQuery request, CancellationToken ct)
    {
        currentUser.EnsureCanAccess(request.BranchId);

        var query = db.Set<Reservation>().AsNoTracking()
            .Where(r => r.BranchId == request.BranchId
                     && r.ReservedFor >= request.From && r.ReservedFor < request.To);
        if (request.Status is { } s) query = query.Where(r => r.Status == s);

        var rows = await (
            from r in query
            join t in db.Set<RestaurantTable>().AsNoTracking() on r.TableId equals t.Id into ts
            from t in ts.DefaultIfEmpty()
            orderby r.ReservedFor
            select new { r, TableCode = t != null ? t.Code : null })
            .ToListAsync(ct);

        return rows.Select(x => ReservationMapper.ToDto(x.r, x.TableCode)).ToList();
    }
}

// ---- Create / update ----

public sealed record CreateReservationCommand(
    Guid BranchId,
    Guid? TableId,
    Guid? CustomerId,
    string GuestName,
    string? Phone,
    int PartySize,
    DateTimeOffset ReservedFor,
    int? DurationMinutes,
    string? Notes) : IRequest<ReservationDto>;

public sealed record UpdateReservationCommand(
    Guid Id,
    Guid? TableId,
    Guid? CustomerId,
    string GuestName,
    string? Phone,
    int PartySize,
    DateTimeOffset ReservedFor,
    int? DurationMinutes,
    string? Notes) : IRequest<ReservationDto>;

public sealed class CreateReservationValidator : AbstractValidator<CreateReservationCommand>
{
    public CreateReservationValidator()
    {
        RuleFor(x => x.BranchId).NotEmpty();
        RuleFor(x => x.GuestName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Phone).MaximumLength(30);
        RuleFor(x => x.PartySize).InclusiveBetween(1, 500);
        RuleFor(x => x.DurationMinutes).InclusiveBetween(15, 720).When(x => x.DurationMinutes.HasValue);
        RuleFor(x => x.Notes).MaximumLength(500);
    }
}

public sealed class UpdateReservationValidator : AbstractValidator<UpdateReservationCommand>
{
    public UpdateReservationValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.GuestName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Phone).MaximumLength(30);
        RuleFor(x => x.PartySize).InclusiveBetween(1, 500);
        RuleFor(x => x.DurationMinutes).InclusiveBetween(15, 720).When(x => x.DurationMinutes.HasValue);
        RuleFor(x => x.Notes).MaximumLength(500);
    }
}

public sealed class CreateReservationHandler(
    IAppDbContext db, ITenantContext tenantContext, ICurrentUser currentUser)
    : IRequestHandler<CreateReservationCommand, ReservationDto>
{
    public async Task<ReservationDto> Handle(CreateReservationCommand request, CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId
            ?? throw new UnauthorizedException("No tenant in current context.");
        currentUser.EnsureCanAccess(request.BranchId);

        if (!await db.Set<Branch>().AsNoTracking().AnyAsync(b => b.Id == request.BranchId, ct))
            throw new NotFoundException("Branch", request.BranchId);

        var reservation = new Reservation(Guid.NewGuid(), tenantId, request.BranchId);
        reservation.SetDetails(
            request.TableId, request.CustomerId, request.GuestName, request.Phone,
            request.PartySize, request.ReservedFor,
            request.DurationMinutes ?? Reservation.DefaultDurationMinutes, request.Notes);

        var tableCode = await ReservationRules.EnsureTableFitsAsync(db, reservation, ct);

        db.Set<Reservation>().Add(reservation);
        await db.SaveChangesAsync(ct);
        return ReservationMapper.ToDto(reservation, tableCode);
    }
}

public sealed class UpdateReservationHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<UpdateReservationCommand, ReservationDto>
{
    public async Task<ReservationDto> Handle(UpdateReservationCommand request, CancellationToken ct)
    {
        var reservation = await db.Set<Reservation>().FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            ?? throw new NotFoundException("Reservation", request.Id);
        currentUser.EnsureCanAccess(reservation.BranchId);

        try
        {
            reservation.SetDetails(
                request.TableId, request.CustomerId, request.GuestName, request.Phone,
                request.PartySize, request.ReservedFor,
                request.DurationMinutes ?? Reservation.DefaultDurationMinutes, request.Notes);
        }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        var tableCode = await ReservationRules.EnsureTableFitsAsync(db, reservation, ct);

        await db.SaveChangesAsync(ct);
        return ReservationMapper.ToDto(reservation, tableCode);
    }
}

// ---- Status changes ----

public enum ReservationAction { Seat, Complete, Cancel, NoShow }

public sealed record ChangeReservationStatusCommand(Guid Id, ReservationAction Action)
    : IRequest<ReservationDto>;

public sealed class ChangeReservationStatusHandler(IAppDbContext db, ICurrentUser currentUser)
    : IRequestHandler<ChangeReservationStatusCommand, ReservationDto>
{
    public async Task<ReservationDto> Handle(ChangeReservationStatusCommand request, CancellationToken ct)
    {
        var reservation = await db.Set<Reservation>().FirstOrDefaultAsync(r => r.Id == request.Id, ct)
            ?? throw new NotFoundException("Reservation", request.Id);
        currentUser.EnsureCanAccess(reservation.BranchId);

        RestaurantTable? table = reservation.TableId is { } tid
            ? await db.Set<RestaurantTable>().FirstOrDefaultAsync(t => t.Id == tid, ct)
            : null;

        try
        {
            switch (request.Action)
            {
                case ReservationAction.Seat:
                    reservation.Seat();
                    if (table is not null)
                    {
                        // Someone else is already eating there: the host needs to know now,
                        // not when the waiter tries to open the order.
                        if (table.Status == TableStatus.Occupied)
                            throw new BusinessRuleException(
                                $"Table {table.Code} is still occupied. Move the booking or clear the table first.");
                        if (table.Status == TableStatus.OutOfService)
                            throw new BusinessRuleException($"Table {table.Code} is out of service.");
                        // The party is at the table before anything is ordered; the till
                        // takes it to Occupied when the order opens.
                        table.SetStatus(TableStatus.Reserved);
                    }
                    break;

                case ReservationAction.Complete:
                    reservation.Complete();
                    // Only release a table this booking was still holding — if an order is
                    // open on it, closing that order is what frees it.
                    if (table?.Status == TableStatus.Reserved) table.SetStatus(TableStatus.Available);
                    break;

                case ReservationAction.Cancel:
                    reservation.Cancel();
                    break;

                case ReservationAction.NoShow:
                    reservation.MarkNoShow();
                    break;
            }
        }
        catch (InvalidOperationException ex) { throw new BusinessRuleException(ex.Message); }

        await db.SaveChangesAsync(ct);
        return ReservationMapper.ToDto(reservation, table?.Code);
    }
}

// ---- Shared ----

internal static class ReservationRules
{
    /// <summary>
    /// A chosen table must be at this branch, in service, big enough, and free for the
    /// whole slot. Returns the table's code for the DTO, or null when none is chosen.
    /// </summary>
    public static async Task<string?> EnsureTableFitsAsync(
        IAppDbContext db, Reservation reservation, CancellationToken ct)
    {
        if (reservation.TableId is not { } tableId) return null;

        var table = await db.Set<RestaurantTable>().AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tableId, ct)
            ?? throw new NotFoundException("Table", tableId);

        if (table.BranchId != reservation.BranchId)
            throw new BusinessRuleException("That table belongs to a different branch.");
        if (!table.IsActive || table.Status == TableStatus.OutOfService)
            throw new BusinessRuleException($"Table {table.Code} is not in service.");
        if (reservation.PartySize > table.Capacity)
            throw new BusinessRuleException(
                $"Table {table.Code} seats {table.Capacity}; this party is {reservation.PartySize}.");

        // Two slots clash when each starts before the other ends. Loaded then compared
        // in memory because the end time is start + a per-row duration.
        var start = reservation.ReservedFor;
        var end = reservation.EndsAt;
        var windowStart = start.AddHours(-12);
        var others = await db.Set<Reservation>().AsNoTracking()
            .Where(r => r.TableId == tableId && r.Id != reservation.Id
                     && (r.Status == ReservationStatus.Booked || r.Status == ReservationStatus.Seated)
                     && r.ReservedFor < end && r.ReservedFor > windowStart)
            .Select(r => new { r.GuestName, r.ReservedFor, r.DurationMinutes })
            .ToListAsync(ct);

        var clash = others.FirstOrDefault(o => o.ReservedFor.AddMinutes(o.DurationMinutes) > start);
        if (clash is not null)
            throw new ConflictException(
                $"Table {table.Code} is already booked for {clash.GuestName} at " +
                $"{clash.ReservedFor.ToOffset(start.Offset):HH:mm}, which overlaps this slot.");

        return table.Code;
    }
}

internal static class ReservationMapper
{
    public static ReservationDto ToDto(Reservation r, string? tableCode) => new(
        r.Id, r.BranchId, r.TableId, tableCode, r.CustomerId,
        r.GuestName, r.Phone, r.PartySize,
        r.ReservedFor, r.DurationMinutes, r.EndsAt,
        r.Status, r.Status.ToString(), r.Notes, r.SeatedAt);
}
