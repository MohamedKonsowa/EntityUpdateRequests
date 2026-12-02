using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EntityUpdateRequests.EntityFrameworkCore;

// Applies requests one at a time. For each one, in a single transaction on the queue's database:
//   1. claim the oldest pending request with a lock other processors skip,
//   2. run its UPDATE against the target table,
//   3. mark it completed.
// On failure the transaction rolls back (nothing is half-applied) and the failure is recorded:
// RetryCount + 1 for errors that may go away, straight to "given up" for ones that can't.
internal sealed class EntityUpdateRequestProcessor<TQueueContext>(
    IServiceScopeFactory scopeFactory,
    EntityUpdateRequestsConfiguration configuration,
    IOptions<EntityUpdateRequestsOptions> options,
    ILogger<EntityUpdateRequestProcessor<TQueueContext>> logger) : IEntityUpdateRequestProcessor
    where TQueueContext : DbContext
{
    private IEntityUpdateSqlDialect Dialect => configuration.Dialect;

    public async Task<EntityUpdateBatchResult> ProcessPendingAsync(int? maxRequests = null, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var limit = maxRequests ?? settings.BatchSize;

        // Requests that fail in this round aren't picked again until the next round.
        var failedThisRound = new List<Guid>();
        var updatedEntities = new HashSet<string>(StringComparer.Ordinal);
        int completed = 0, failed = 0;

        while (completed + failed < limit && !cancellationToken.IsCancellationRequested)
        {
            var outcome = await ProcessNextAsync(settings.MaxRetries, failedThisRound, updatedEntities, cancellationToken);
            if (outcome is null)
                break;

            if (outcome.Value) completed++;
            else failed++;
        }

        if (updatedEntities.Count > 0)
            await NotifyHandlersAsync(updatedEntities, cancellationToken);

        return new EntityUpdateBatchResult(completed, failed, updatedEntities);
    }

    // true: completed, false: failed, null: nothing left to process.
    private async Task<bool?> ProcessNextAsync(int maxRetries, List<Guid> failedThisRound, HashSet<string> updatedEntities, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TQueueContext>();
        var queueType = QueueEntityType(db);

        EntityUpdateRequest? request;
        Exception error;

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            request = await ClaimNextAsync(db, queueType, maxRetries, failedThisRound, cancellationToken);
            if (request is null)
                return null;

            try
            {
                var rowsAffected = await ApplyAsync(db, scope.ServiceProvider, request, cancellationToken);

                request.IsCompleted = true;
                request.Notes = rowsAffected == 0 ? "The target row no longer exists; nothing was updated." : null;
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                if (rowsAffected > 0)
                    updatedEntities.Add(request.EntityName);
                return true;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                error = ex;
            }
        }

        await RecordFailureAsync(db, request, error, maxRetries);
        failedThisRound.Add(request.Id);
        return false;
    }

    private async Task<EntityUpdateRequest?> ClaimNextAsync(TQueueContext db, IEntityType queueType, int maxRetries, List<Guid> skip, CancellationToken cancellationToken)
    {
        var table = queueType.GetTableName()!;
        var schema = queueType.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(table, schema);
        string Column(string property) => Dialect.QuoteIdentifier(queueType.FindProperty(property)!.GetColumnName(storeObject)!);

        var parameters = new List<object> { CreateParameter(db, Dialect.ParameterPlaceholder("maxRetries"), maxRetries) };
        var excluded = new List<string>();
        for (var i = 0; i < skip.Count; i++)
        {
            var name = Dialect.ParameterPlaceholder($"skip{i}");
            excluded.Add(name);
            parameters.Add(CreateParameter(db, name, skip[i]));
        }

        var sql = Dialect.BuildClaimNextSql(new EntityUpdateClaimQuery(
            Table: schema is null ? Dialect.QuoteIdentifier(table) : $"{Dialect.QuoteIdentifier(schema)}.{Dialect.QuoteIdentifier(table)}",
            IdColumn: Column(nameof(EntityUpdateRequest.Id)),
            IsCompletedColumn: Column(nameof(EntityUpdateRequest.IsCompleted)),
            RetryCountColumn: Column(nameof(EntityUpdateRequest.RetryCount)),
            CreationDateColumn: Column(nameof(EntityUpdateRequest.SystemCreationDate)),
            MaxRetriesParameter: Dialect.ParameterPlaceholder("maxRetries"),
            ExcludedIdParameters: excluded));

        var claimed = await db.Set<EntityUpdateRequest>().FromSqlRaw(sql, parameters.ToArray()).ToListAsync(cancellationToken);
        return claimed.FirstOrDefault();
    }

    private async Task<int> ApplyAsync(TQueueContext db, IServiceProvider services, EntityUpdateRequest request, CancellationToken cancellationToken)
    {
        var target = configuration.Find(request.EntityName)
            ?? throw new PermanentEntityUpdateException($"'{request.EntityName}' isn't a registered update target.");

        // Only the target context's model is used (for table and column names). The UPDATE runs on the queue's
        // connection, so it commits or rolls back together with the "completed" flag.
        var targetContext = (DbContext)services.GetRequiredService(target.ContextType);
        EnsureSameDatabase(db, targetContext);

        var command = EntityUpdateSqlBuilder.Build(targetContext.Model, target, request, Dialect);
        var parameters = command.Parameters.Select(p => CreateParameter(db, p.Key, p.Value)).ToArray<object>();
        return await db.Database.ExecuteSqlRawAsync(command.Sql, parameters, cancellationToken);
    }

    private async Task RecordFailureAsync(TQueueContext db, EntityUpdateRequest request, Exception error, int maxRetries)
    {
        var permanent = error is PermanentEntityUpdateException;
        var notes = error.Message.Length <= EntityUpdateRequest.NotesMaxLength
            ? error.Message
            : error.Message[..(EntityUpdateRequest.NotesMaxLength - 1)] + "…";

        var requests = db.Set<EntityUpdateRequest>().Where(r => r.Id == request.Id);
        if (permanent)
            await requests.ExecuteUpdateAsync(set => set.SetProperty(r => r.RetryCount, maxRetries).SetProperty(r => r.Notes, notes));
        else
            await requests.ExecuteUpdateAsync(set => set.SetProperty(r => r.RetryCount, r => r.RetryCount + 1).SetProperty(r => r.Notes, notes));

        if (permanent || request.RetryCount + 1 >= maxRetries)
            logger.LogError(error, "Gave up on entity update request {RequestId} for {EntityName} {EntityRowId}: {Notes}", request.Id, request.EntityName, request.EntityRowId, notes);
        else
            logger.LogWarning(error, "Entity update request {RequestId} for {EntityName} {EntityRowId} failed (attempt {Attempt}); it will be retried", request.Id, request.EntityName, request.EntityRowId, request.RetryCount + 1);
    }

    private async Task NotifyHandlersAsync(IReadOnlyCollection<string> updatedEntities, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        foreach (var handler in scope.ServiceProvider.GetServices<IEntityUpdatesAppliedHandler>())
        {
            try
            {
                await handler.OnEntitiesUpdatedAsync(updatedEntities, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The updates are already committed; a failing handler mustn't make them look failed.
                logger.LogError(ex, "{Handler} failed after entity updates were applied", handler.GetType().Name);
            }
        }
    }

    internal static IEntityType QueueEntityType(DbContext db)
        => db.Model.FindEntityType(typeof(EntityUpdateRequest))
           ?? throw new InvalidOperationException($"{db.GetType().Name} doesn't map EntityUpdateRequest. Call modelBuilder.AddEntityUpdateRequests() in its OnModelCreating.");

    private static DbParameter CreateParameter(DbContext db, string name, object? value)
    {
        using var command = db.Database.GetDbConnection().CreateCommand();
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        return parameter;
    }

    // The target's UPDATE runs on the queue's connection, so it must be the same database.
    private static void EnsureSameDatabase(DbContext queue, DbContext target)
    {
        if (ReferenceEquals(queue, target))
            return;

        var queueConnection = queue.Database.GetDbConnection();
        var targetConnection = target.Database.GetDbConnection();
        if (!string.Equals(queueConnection.DataSource, targetConnection.DataSource, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(queueConnection.Database, targetConnection.Database, StringComparison.OrdinalIgnoreCase))
        {
            throw new PermanentEntityUpdateException($"{target.GetType().Name} uses a different database from the queue; update targets must share the queue's database.");
        }
    }
}
