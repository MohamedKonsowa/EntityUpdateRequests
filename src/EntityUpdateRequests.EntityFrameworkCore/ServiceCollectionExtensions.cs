using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EntityUpdateRequests.EntityFrameworkCore;

/// <summary>Registers entity update requests.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Stores requests in <typeparamref name="TQueueContext"/> (call <c>modelBuilder.AddEntityUpdateRequests()</c> in it)
    /// and processes them in the background. Register the entities requests may change with <c>AddTarget</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddEntityUpdateRequests&lt;AppDbContext&gt;(updates => updates
    ///     .BindConfiguration("EntityUpdates")
    ///     .AddTarget&lt;Product&gt;(p => p.SoldQuantity, p => p.LastOrderedAt)
    ///     .AddTarget&lt;AppUser, IdentityContext&gt;(u => u.OrdersCount));
    /// </code>
    /// </example>
    public static IServiceCollection AddEntityUpdateRequests<TQueueContext>(this IServiceCollection services, Action<EntityUpdateRequestsBuilder<TQueueContext>> configure)
        where TQueueContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new EntityUpdateRequestsBuilder<TQueueContext>(services);
        configure(builder);

        services.AddOptions<EntityUpdateRequestsOptions>()
                .Validate(o => o.BatchSize > 0 && o.MaxRetries > 0 && o.PollInterval > TimeSpan.Zero && o.CleanupInterval > TimeSpan.Zero,
                          "EntityUpdateRequestsOptions: BatchSize, MaxRetries, PollInterval and CleanupInterval must be positive.")
                .ValidateOnStart();

        services.AddSingleton(new EntityUpdateRequestsConfiguration(builder.Targets, builder.Dialect));
        services.TryAddScoped<IEntityUpdateRequestQueue, EntityUpdateRequestQueue<TQueueContext>>();
        services.TryAddScoped<IEntityUpdateRequestStore, EntityUpdateRequestStore<TQueueContext>>();
        services.TryAddSingleton<IEntityUpdateRequestProcessor, EntityUpdateRequestProcessor<TQueueContext>>();

        if (builder.RunBackgroundWorker)
            services.AddHostedService<EntityUpdateRequestWorker>();

        return services;
    }
}

/// <summary>Configures <c>AddEntityUpdateRequests</c>.</summary>
public sealed class EntityUpdateRequestsBuilder<TQueueContext> where TQueueContext : DbContext
{
    internal EntityUpdateRequestsBuilder(IServiceCollection services) => Services = services;

    /// <summary>The service collection being configured.</summary>
    public IServiceCollection Services { get; }

    internal List<EntityUpdateTarget> Targets { get; } = [];
    internal IEntityUpdateSqlDialect Dialect { get; private set; } = new SqlServerEntityUpdateSqlDialect();
    internal bool RunBackgroundWorker { get; private set; } = true;

    /// <summary>
    /// Lets requests change these properties of <typeparamref name="TEntity"/>, which is mapped by the queue's DbContext.
    /// Requests name it by its class name.
    /// </summary>
    public EntityUpdateRequestsBuilder<TQueueContext> AddTarget<TEntity>(params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class
        => AddTarget<TEntity, TQueueContext>(typeof(TEntity).Name, properties);

    /// <summary>
    /// Lets requests change these properties of <typeparamref name="TEntity"/>, which is mapped by
    /// <typeparamref name="TTargetContext"/>. That context must use the same database as the queue.
    /// </summary>
    public EntityUpdateRequestsBuilder<TQueueContext> AddTarget<TEntity, TTargetContext>(params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class
        where TTargetContext : DbContext
        => AddTarget<TEntity, TTargetContext>(typeof(TEntity).Name, properties);

    /// <summary>As <see cref="AddTarget{TEntity, TTargetContext}(Expression{Func{TEntity, object}}[])"/>, with a custom entity name for requests.</summary>
    public EntityUpdateRequestsBuilder<TQueueContext> AddTarget<TEntity, TTargetContext>(string entityName, params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class
        where TTargetContext : DbContext
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        if (properties.Length == 0)
            throw new ArgumentException("List at least one property requests may change.", nameof(properties));
        if (Targets.Any(t => t.EntityName == entityName))
            throw new InvalidOperationException($"An update target named '{entityName}' is already registered.");

        var names = properties.Select(EntityUpdateRequestBuilder<TEntity>.PropertyName).ToHashSet(StringComparer.Ordinal);
        Targets.Add(new EntityUpdateTarget(entityName, typeof(TEntity), typeof(TTargetContext), names));
        return this;
    }

    /// <summary>Changes the processing settings.</summary>
    public EntityUpdateRequestsBuilder<TQueueContext> Configure(Action<EntityUpdateRequestsOptions> configure)
    {
        Services.Configure(configure);
        return this;
    }

    /// <summary>Reads the processing settings from a configuration section, e.g. <c>"EntityUpdates"</c>.</summary>
    public EntityUpdateRequestsBuilder<TQueueContext> BindConfiguration(string sectionPath)
    {
        Services.AddOptions<EntityUpdateRequestsOptions>().BindConfiguration(sectionPath);
        return this;
    }

    /// <summary>Uses another database's SQL (SQL Server is the default).</summary>
    public EntityUpdateRequestsBuilder<TQueueContext> UseSqlDialect(IEntityUpdateSqlDialect dialect)
    {
        Dialect = dialect ?? throw new ArgumentNullException(nameof(dialect));
        return this;
    }

    /// <summary>Runs <typeparamref name="THandler"/> (scoped) after each processing round that changed rows.</summary>
    public EntityUpdateRequestsBuilder<TQueueContext> AddAppliedHandler<THandler>() where THandler : class, IEntityUpdatesAppliedHandler
    {
        Services.AddScoped<IEntityUpdatesAppliedHandler, THandler>();
        return this;
    }

    /// <summary>Doesn't register the background worker: you call <see cref="IEntityUpdateRequestProcessor"/> yourself.</summary>
    public EntityUpdateRequestsBuilder<TQueueContext> WithoutBackgroundWorker()
    {
        RunBackgroundWorker = false;
        return this;
    }
}
