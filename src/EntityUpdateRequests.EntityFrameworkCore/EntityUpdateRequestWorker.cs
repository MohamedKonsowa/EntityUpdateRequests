using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EntityUpdateRequests.EntityFrameworkCore;

// Drains the queue: processes batches back to back while there's work, then waits PollInterval.
// Also deletes old completed requests every CleanupInterval.
internal sealed class EntityUpdateRequestWorker(
    IEntityUpdateRequestProcessor processor,
    IServiceScopeFactory scopeFactory,
    IOptions<EntityUpdateRequestsOptions> options,
    ILogger<EntityUpdateRequestWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextCleanup = DateTime.UtcNow;

        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = options.Value;
            var fullBatch = false;
            try
            {
                var result = await processor.ProcessPendingAsync(settings.BatchSize, stoppingToken);
                fullBatch = result.Attempted >= settings.BatchSize;
                if (result.Attempted > 0)
                    logger.LogInformation("Entity update requests: {Completed} completed, {Failed} failed", result.Completed, result.Failed);

                if (DateTime.UtcNow >= nextCleanup)
                {
                    nextCleanup = DateTime.UtcNow + settings.CleanupInterval;
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var removed = await scope.ServiceProvider.GetRequiredService<IEntityUpdateRequestStore>()
                                             .DeleteCompletedBeforeAsync(DateTime.UtcNow - settings.Retention, stoppingToken);
                    if (removed > 0)
                        logger.LogInformation("Deleted {Count} completed entity update requests", removed);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Processing entity update requests failed");
            }

            // After a full batch more work is probably waiting, so carry on straight away.
            if (fullBatch)
                continue;

            try
            {
                await Task.Delay(settings.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
