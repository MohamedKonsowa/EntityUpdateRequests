using System.Linq.Expressions;

namespace EntityUpdateRequests;

/// <summary>
/// Builds an <see cref="EntityUpdateRequest"/> with property names taken from expressions, so renaming a
/// property can't silently break a request. Converts implicitly to <see cref="EntityUpdateRequest"/>.
/// </summary>
public sealed class EntityUpdateRequestBuilder<TEntity>
{
    private readonly string _entityName;
    private readonly object _entityRowId;
    private readonly List<EntityPropertyUpdateRequest> _propertyRequests = [];

    internal EntityUpdateRequestBuilder(string entityName, object entityRowId)
    {
        _entityName = entityName;
        _entityRowId = entityRowId;
    }

    /// <summary><c>property = value</c>.</summary>
    public EntityUpdateRequestBuilder<TEntity> Overwrite<TValue>(Expression<Func<TEntity, TValue>> property, TValue value)
        => Add(property, value, RequestUpdateValueMode.Overwrite);

    /// <summary><c>property = property + amount</c>.</summary>
    public EntityUpdateRequestBuilder<TEntity> Increment<TValue>(Expression<Func<TEntity, TValue>> property, TValue amount)
        => Add(property, amount, RequestUpdateValueMode.Increment);

    /// <summary><c>property = property - amount</c>.</summary>
    public EntityUpdateRequestBuilder<TEntity> Decrement<TValue>(Expression<Func<TEntity, TValue>> property, TValue amount)
        => Add(property, amount, RequestUpdateValueMode.Decrement);

    /// <summary>Keeps the larger of the property and <paramref name="value"/>.</summary>
    public EntityUpdateRequestBuilder<TEntity> Maximum<TValue>(Expression<Func<TEntity, TValue>> property, TValue value)
        => Add(property, value, RequestUpdateValueMode.Maximum);

    /// <summary>Keeps the smaller of the property and <paramref name="value"/>.</summary>
    public EntityUpdateRequestBuilder<TEntity> Minimum<TValue>(Expression<Func<TEntity, TValue>> property, TValue value)
        => Add(property, value, RequestUpdateValueMode.Minimum);

    /// <summary>Creates the request.</summary>
    public EntityUpdateRequest Build() => EntityUpdateRequest.Create(_entityName, _entityRowId, _propertyRequests);

    /// <summary>Creates the request.</summary>
    public static implicit operator EntityUpdateRequest(EntityUpdateRequestBuilder<TEntity> builder) => builder.Build();

    private EntityUpdateRequestBuilder<TEntity> Add<TValue>(Expression<Func<TEntity, TValue>> property, TValue value, RequestUpdateValueMode mode)
    {
        _propertyRequests.Add(EntityPropertyUpdateRequest.Create(PropertyName(property), value, mode));
        return this;
    }

    // Accepts only a direct property of the entity, e.g. p => p.SoldQuantity.
    internal static string PropertyName(LambdaExpression property)
    {
        var body = property.Body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
            ? convert.Operand
            : property.Body;

        if (body is MemberExpression { Member: System.Reflection.PropertyInfo info } member && member.Expression == property.Parameters[0])
            return info.Name;

        throw new ArgumentException($"Use a property of {typeof(TEntity).Name} directly, like e => e.Name (got {property}).", nameof(property));
    }
}
