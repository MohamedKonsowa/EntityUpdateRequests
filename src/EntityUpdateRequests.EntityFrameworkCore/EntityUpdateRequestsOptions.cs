namespace EntityUpdateRequests.EntityFrameworkCore;

/// <summary>Processing settings. Bind them from configuration with <c>BindConfiguration("EntityUpdates")</c>.</summary>
public sealed class EntityUpdateRequestsOptions
{
    /// <summary>How long the background worker waits when the queue is empty. This is the usual delay before changes show up.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Requests processed per round before the worker checks the queue again.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>Failed attempts before a request is given up on. It stays in the table for an operator to retry.</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>Completed requests older than this are deleted by the background worker.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How often the background worker deletes old completed requests.</summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);
}
