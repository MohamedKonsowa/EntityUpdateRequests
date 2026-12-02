using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EntityUpdateRequests.EntityFrameworkCore;

// Adds requests to the scoped queue DbContext, the same instance the application saves its own changes with.
internal sealed class EntityUpdateRequestQueue<TQueueContext>(TQueueContext db) : IEntityUpdateRequestQueue
    where TQueueContext : DbContext
{
    public void Enqueue(EntityUpdateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        EntityUpdateRequestProcessor<TQueueContext>.QueueEntityType(db);
        db.Set<EntityUpdateRequest>().Add(request);
    }

    public void Enqueue(IEnumerable<EntityUpdateRequest> requests)
    {
        foreach (var request in requests)
            Enqueue(request);
    }
}

internal sealed class EntityUpdateRequestStore<TQueueContext>(TQueueContext db, IOptions<EntityUpdateRequestsOptions> options) : IEntityUpdateRequestStore
    where TQueueContext : DbContext
{
    private int MaxRetries => options.Value.MaxRetries;

    private IQueryable<EntityUpdateRequest> Requests => db.Set<EntityUpdateRequest>();

    public async Task<EntityUpdateRequestSummary> GetSummaryAsync(CancellationToken cancellationToken = default)
    {
        var maxRetries = MaxRetries;
        var requests = Requests.AsNoTracking();
        var pending = requests.Where(r => !r.IsCompleted && r.RetryCount < maxRetries);

        return new EntityUpdateRequestSummary(
            Pending: await pending.CountAsync(cancellationToken),
            Failed: await requests.CountAsync(r => !r.IsCompleted && r.RetryCount >= maxRetries, cancellationToken),
            Completed: await requests.CountAsync(r => r.IsCompleted, cancellationToken),
            OldestPendingAt: await pending.OrderBy(r => r.SystemCreationDate).Select(r => (DateTime?)r.SystemCreationDate).FirstOrDefaultAsync(cancellationToken));
    }

    public async Task<IReadOnlyList<EntityUpdateRequest>> GetFailedAsync(int take = 50, CancellationToken cancellationToken = default)
    {
        var maxRetries = MaxRetries;
        return await Requests.AsNoTracking()
                             .Where(r => !r.IsCompleted && r.RetryCount >= maxRetries)
                             .OrderByDescending(r => r.SystemCreationDate)
                             .Take(take)
                             .ToListAsync(cancellationToken);
    }

    public async Task<int> RetryFailedAsync(CancellationToken cancellationToken = default)
    {
        var maxRetries = MaxRetries;
        return await Requests.Where(r => !r.IsCompleted && r.RetryCount >= maxRetries)
                             .ExecuteUpdateAsync(set => set.SetProperty(r => r.RetryCount, 0), cancellationToken);
    }

    public async Task<int> DeleteCompletedBeforeAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default)
        => await Requests.Where(r => r.IsCompleted && r.SystemCreationDate < cutoffUtc)
                         .ExecuteDeleteAsync(cancellationToken);
}
