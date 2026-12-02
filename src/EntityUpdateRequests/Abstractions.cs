namespace EntityUpdateRequests;

/// <summary>Adds requests to the current unit of work.</summary>
public interface IEntityUpdateRequestQueue
{
    /// <summary>
    /// Adds the request to the queue's DbContext without saving. It's saved by your own <c>SaveChanges</c>,
    /// inside your transaction, so it's only queued if your change is saved too.
    /// </summary>
    void Enqueue(EntityUpdateRequest request);

    /// <summary>Adds several requests; see <see cref="Enqueue(EntityUpdateRequest)"/>.</summary>
    void Enqueue(IEnumerable<EntityUpdateRequest> requests);
}

/// <summary>Applies queued requests. Safe to run on several servers at once.</summary>
public interface IEntityUpdateRequestProcessor
{
    /// <summary>Processes up to <paramref name="maxRequests"/> pending requests (the configured batch size when null).</summary>
    Task<EntityUpdateBatchResult> ProcessPendingAsync(int? maxRequests = null, CancellationToken cancellationToken = default);
}

/// <summary>What one processing round did.</summary>
/// <param name="Completed">Requests applied (including ones whose target row no longer existed).</param>
/// <param name="Failed">Requests that failed in this round (they're retried or given up on).</param>
/// <param name="UpdatedEntityNames">Entities that had at least one row changed.</param>
public sealed record EntityUpdateBatchResult(int Completed, int Failed, IReadOnlyCollection<string> UpdatedEntityNames)
{
    /// <summary>Requests attempted in this round.</summary>
    public int Attempted => Completed + Failed;
}

/// <summary>Queries and maintenance for operators (e.g. behind admin endpoints).</summary>
public interface IEntityUpdateRequestStore
{
    /// <summary>Counts of pending, failed and completed requests.</summary>
    Task<EntityUpdateRequestSummary> GetSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>Requests that used up their retries, newest first.</summary>
    Task<IReadOnlyList<EntityUpdateRequest>> GetFailedAsync(int take = 50, CancellationToken cancellationToken = default);

    /// <summary>Puts every given-up request back in the queue. Returns how many.</summary>
    Task<int> RetryFailedAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes completed requests created before <paramref name="cutoffUtc"/>. Returns how many.</summary>
    Task<int> DeleteCompletedBeforeAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default);
}

/// <summary>Queue health at a glance.</summary>
/// <param name="Pending">Waiting to be processed (including failed ones that will be retried).</param>
/// <param name="Failed">Gave up after the maximum number of attempts.</param>
/// <param name="Completed">Applied and not yet cleaned up.</param>
/// <param name="OldestPendingAt">Creation time of the oldest pending request (UTC); an old value means processing is behind or stopped.</param>
public sealed record EntityUpdateRequestSummary(int Pending, int Failed, int Completed, DateTime? OldestPendingAt);

/// <summary>
/// Called after a processing round that changed at least one row, e.g. to clear caches that show the updated entities.
/// Register implementations with <c>AddAppliedHandler&lt;T&gt;()</c>.
/// </summary>
public interface IEntityUpdatesAppliedHandler
{
    /// <summary>Handles the names of the entities that changed in this round.</summary>
    Task OnEntitiesUpdatedAsync(IReadOnlyCollection<string> entityNames, CancellationToken cancellationToken);
}

/// <summary>The request can never succeed (unknown entity or property, bad value): it's given up on without retries.</summary>
public class PermanentEntityUpdateException(string message) : Exception(message);
