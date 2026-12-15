using CloudRestaurent.Domain.Common;

namespace CloudRestaurent.Modules.Restaurant.Domain;

public enum ReservationStatus
{
    Booked    = 0,
    Seated    = 1,
    Completed = 2,
    Cancelled = 3,
    NoShow    = 4
}

/// <summary>
/// A table held for a party at a time. The guest is recorded by name and phone on the
/// booking itself: most people who ring to book are not customers on file yet, and a
/// host taking a call shouldn't have to create one first. <see cref="CustomerId"/> links
/// the booking to a known customer when there is one.
/// </summary>
public class Reservation : AuditableEntity<Guid>, ITenantScoped
{
    public const int DefaultDurationMinutes = 90;

    public Guid TenantId { get; set; }
    public Guid BranchId { get; private set; }

    /// <summary>Null while the booking is taken but no table has been chosen yet.</summary>
    public Guid? TableId { get; private set; }
    public Guid? CustomerId { get; private set; }

    public string GuestName { get; private set; } = null!;
    public string? Phone { get; private set; }
    public int PartySize { get; private set; }

    public DateTimeOffset ReservedFor { get; private set; }

    /// <summary>How long the table is held, which is what makes two bookings clash.</summary>
    public int DurationMinutes { get; private set; }

    public ReservationStatus Status { get; private set; }
    public string? Notes { get; private set; }
    public DateTimeOffset? SeatedAt { get; private set; }

    private Reservation() { }

    public Reservation(Guid id, Guid tenantId, Guid branchId)
    {
        Id = id;
        TenantId = tenantId;
        BranchId = branchId;
        Status = ReservationStatus.Booked;
    }

    public DateTimeOffset EndsAt => ReservedFor.AddMinutes(DurationMinutes);

    /// <summary>Still holding its table: booked for later, or sitting at it now.</summary>
    public bool HoldsTable => Status is ReservationStatus.Booked or ReservationStatus.Seated;

    public void SetDetails(
        Guid? tableId, Guid? customerId, string guestName, string? phone,
        int partySize, DateTimeOffset reservedFor, int durationMinutes, string? notes)
    {
        if (Status != ReservationStatus.Booked)
            throw new InvalidOperationException(
                $"Reservation is {Status}; only a booked reservation can be changed.");
        if (string.IsNullOrWhiteSpace(guestName))
            throw new ArgumentException("Guest name is required.", nameof(guestName));
        if (partySize < 1) throw new ArgumentOutOfRangeException(nameof(partySize));
        if (durationMinutes < 15) throw new ArgumentOutOfRangeException(nameof(durationMinutes));

        TableId = tableId;
        CustomerId = customerId;
        GuestName = guestName.Trim();
        Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        PartySize = partySize;
        ReservedFor = reservedFor;
        DurationMinutes = durationMinutes;
        Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
    }

    public void Seat()
    {
        Require(ReservationStatus.Booked, "seated");
        if (TableId is null)
            throw new InvalidOperationException("Choose a table before seating this party.");
        Status = ReservationStatus.Seated;
        SeatedAt = DateTimeOffset.UtcNow;
    }

    public void Complete()
    {
        Require(ReservationStatus.Seated, "completed");
        Status = ReservationStatus.Completed;
    }

    public void Cancel()
    {
        Require(ReservationStatus.Booked, "cancelled");
        Status = ReservationStatus.Cancelled;
    }

    public void MarkNoShow()
    {
        Require(ReservationStatus.Booked, "marked as a no-show");
        Status = ReservationStatus.NoShow;
    }

    private void Require(ReservationStatus expected, string verb)
    {
        if (Status != expected)
            throw new InvalidOperationException(
                $"Reservation is {Status} and can't be {verb}.");
    }
}
