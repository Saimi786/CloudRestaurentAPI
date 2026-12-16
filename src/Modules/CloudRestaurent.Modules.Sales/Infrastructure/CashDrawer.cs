using CloudRestaurent.Application.Common.Abstractions;
using CloudRestaurent.Modules.Sales.Domain;
using Microsoft.EntityFrameworkCore;

namespace CloudRestaurent.Modules.Sales.Infrastructure;

public sealed class CashDrawer(IAppDbContext db) : ICashDrawer
{
    public async Task PayOutAsync(
        Guid userId, decimal amount, Guid sourceId, string? reference, string? note, CancellationToken ct)
    {
        var shift = await db.Set<CashRegisterShift>()
            .FirstOrDefaultAsync(s => s.Status == ShiftStatus.Open && s.OpenedByUserId == userId, ct);
        if (shift is not null)
            db.Set<CashRegisterShiftMovement>().Add(shift.RecordMovement(
                ShiftMovementType.PaidOut, amount, sourceId, reference, note));
    }
}
