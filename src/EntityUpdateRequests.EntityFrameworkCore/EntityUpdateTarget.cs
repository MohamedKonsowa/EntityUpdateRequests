namespace EntityUpdateRequests.EntityFrameworkCore;

/// <summary>An entity that requests may change, and the only properties they may change on it.</summary>
/// <param name="EntityName">The name requests use (<see cref="EntityUpdateRequest.EntityName"/>).</param>
/// <param name="EntityType">The entity's CLR type.</param>
/// <param name="ContextType">The DbContext that maps it. It must use the same database as the queue.</param>
/// <param name="UpdatableProperties">C# property names requests are allowed to change.</param>
public sealed record EntityUpdateTarget(string EntityName, Type EntityType, Type ContextType, IReadOnlySet<string> UpdatableProperties);

// Everything registered by AddEntityUpdateRequests, shared by the processor.
internal sealed class EntityUpdateRequestsConfiguration(IEnumerable<EntityUpdateTarget> targets, IEntityUpdateSqlDialect dialect)
{
    private readonly Dictionary<string, EntityUpdateTarget> _targets = targets.ToDictionary(t => t.EntityName, StringComparer.Ordinal);

    public IEntityUpdateSqlDialect Dialect { get; } = dialect;

    public IReadOnlyCollection<EntityUpdateTarget> Targets => _targets.Values;

    public EntityUpdateTarget? Find(string entityName) => _targets.GetValueOrDefault(entityName);
}
