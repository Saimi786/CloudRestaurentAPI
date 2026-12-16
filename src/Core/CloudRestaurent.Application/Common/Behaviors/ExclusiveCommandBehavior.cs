using CloudRestaurent.Application.Common.Abstractions;
using MediatR;

namespace CloudRestaurent.Application.Common.Behaviors;

/// <summary>Runs each <see cref="IExclusiveCommand"/> alone for its tenant, in one transaction.</summary>
public sealed class ExclusiveCommandBehavior<TRequest, TResponse>(
    IAppDbContext db, ITenantContext tenant, AfterCommitQueue afterCommit)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(
        TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (request is not IExclusiveCommand || tenant.TenantId is not { } tenantId)
            return await next(cancellationToken);

        await using var tx = await db.BeginTransactionAsync(cancellationToken);
        // Already inside another command's transaction, which holds the lock.
        if (tx is null) return await next(cancellationToken);

        await db.LockTenantAsync(tenantId, cancellationToken);
        afterCommit.Begin();
        TResponse response;
        try
        {
            response = await next(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            afterCommit.Abandon();
            throw;
        }
        await afterCommit.FlushAsync();
        return response;
    }
}
