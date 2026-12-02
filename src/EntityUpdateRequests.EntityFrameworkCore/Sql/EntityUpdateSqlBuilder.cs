using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EntityUpdateRequests.EntityFrameworkCore;

internal sealed record EntityUpdateCommand(string Sql, IReadOnlyList<KeyValuePair<string, object?>> Parameters);

// Turns one request into a single parameterized UPDATE. Table and column names come from the EF Core model
// (never from the request), values are always parameters, and every property is checked against the
// target's allowlist first.
internal static class EntityUpdateSqlBuilder
{
    private static readonly HashSet<Type> NumericTypes =
        [typeof(int), typeof(long), typeof(short), typeof(byte), typeof(decimal), typeof(double), typeof(float)];

    private static readonly HashSet<Type> OrderedNonNumericTypes =
        [typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan)];

    public static EntityUpdateCommand Build(IModel model, EntityUpdateTarget target, EntityUpdateRequest request, IEntityUpdateSqlDialect dialect)
    {
        var entityType = model.FindEntityType(target.EntityType)
            ?? throw new PermanentEntityUpdateException($"{target.EntityType.Name} isn't mapped in {target.ContextType.Name}.");

        var table = entityType.GetTableName()
            ?? throw new PermanentEntityUpdateException($"{target.EntityType.Name} isn't mapped to a table.");
        var schema = entityType.GetSchema();
        var storeObject = StoreObjectIdentifier.Table(table, schema);

        var keyProperties = entityType.FindPrimaryKey()?.Properties;
        if (keyProperties is not { Count: 1 })
            throw new PermanentEntityUpdateException($"{target.EntityType.Name} needs a single-column primary key.");
        var key = keyProperties[0];

        IReadOnlyList<EntityPropertyUpdateRequest> propertyRequests;
        try
        {
            propertyRequests = request.GetPropertyRequests();
        }
        catch (JsonException ex)
        {
            throw new PermanentEntityUpdateException($"The property updates aren't valid JSON: {ex.Message}");
        }

        if (propertyRequests.Count == 0)
            throw new PermanentEntityUpdateException("The request has no property updates.");

        var duplicate = propertyRequests.GroupBy(p => p.ToBeUpdatedPropertyName).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new PermanentEntityUpdateException($"{duplicate.Key} appears more than once in one request.");

        var keyParameter = dialect.ParameterPlaceholder("key");
        var parameters = new List<KeyValuePair<string, object?>> { new(keyParameter, ConvertValue(request.EntityRowId, key)) };
        var assignments = new List<string>();

        for (var i = 0; i < propertyRequests.Count; i++)
        {
            var propertyRequest = propertyRequests[i];
            var name = propertyRequest.ToBeUpdatedPropertyName;

            if (!target.UpdatableProperties.Contains(name))
                throw new PermanentEntityUpdateException($"{target.EntityName}.{name} can't be changed by update requests.");

            var property = entityType.FindProperty(name)
                ?? throw new PermanentEntityUpdateException($"{target.EntityName}.{name} doesn't exist.");

            var column = dialect.QuoteIdentifier(property.GetColumnName(storeObject)
                ?? throw new PermanentEntityUpdateException($"{target.EntityName}.{name} isn't mapped to a column."));
            var parameter = dialect.ParameterPlaceholder($"v{i}");
            var value = ConvertValue(propertyRequest.NewValue, property);
            parameters.Add(new(parameter, value));

            assignments.Add(propertyRequest.RequestUpdateValueMode switch
            {
                RequestUpdateValueMode.Overwrite => $"{column} = {parameter}",
                RequestUpdateValueMode.Increment => RequireNumber(property, $"{column} = {column} + {parameter}"),
                RequestUpdateValueMode.Decrement => RequireNumber(property, $"{column} = {column} - {parameter}"),
                RequestUpdateValueMode.Maximum => RequireOrdered(property, value, $"{column} = CASE WHEN {column} IS NULL OR {column} < {parameter} THEN {parameter} ELSE {column} END"),
                RequestUpdateValueMode.Minimum => RequireOrdered(property, value, $"{column} = CASE WHEN {column} IS NULL OR {column} > {parameter} THEN {parameter} ELSE {column} END"),
                _ => throw new PermanentEntityUpdateException($"Unknown update mode {propertyRequest.RequestUpdateValueMode}."),
            });
        }

        var tableSql = schema is null
            ? dialect.QuoteIdentifier(table)
            : $"{dialect.QuoteIdentifier(schema)}.{dialect.QuoteIdentifier(table)}";
        var keyColumn = dialect.QuoteIdentifier(key.GetColumnName(storeObject)!);

        return new EntityUpdateCommand($"UPDATE {tableSql} SET {string.Join(", ", assignments)} WHERE {keyColumn} = {keyParameter}", parameters);
    }

    private static Type BaseType(IReadOnlyProperty property) => Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;

    private static string RequireNumber(IReadOnlyProperty property, string sql)
        => NumericTypes.Contains(BaseType(property))
            ? sql
            : throw new PermanentEntityUpdateException($"{property.Name} isn't a number, so it can't be incremented or decremented.");

    private static string RequireOrdered(IReadOnlyProperty property, object? value, string sql)
        => (NumericTypes.Contains(BaseType(property)) || OrderedNonNumericTypes.Contains(BaseType(property))) && value is not null
            ? sql
            : throw new PermanentEntityUpdateException($"Maximum and Minimum only work on number, date and time properties, not {property.Name}.");

    // Parses the invariant-culture text into the property's type, then applies the property's EF value
    // converter (e.g. enums stored as strings) so the parameter matches the column.
    internal static object? ConvertValue(string? raw, IProperty property)
    {
        if (raw is null)
        {
            return property.IsNullable
                ? null
                : throw new PermanentEntityUpdateException($"{property.Name} can't be set to null.");
        }

        var type = BaseType(property);
        object value;
        try
        {
            value = type switch
            {
                _ when type == typeof(string) => raw,
                _ when type == typeof(int) => int.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture),
                _ when type == typeof(long) => long.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture),
                _ when type == typeof(short) => short.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture),
                _ when type == typeof(byte) => byte.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture),
                _ when type == typeof(decimal) => decimal.Parse(raw, NumberStyles.Number, CultureInfo.InvariantCulture),
                _ when type == typeof(double) => double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture),
                _ when type == typeof(float) => float.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture),
                _ when type == typeof(bool) => bool.Parse(raw),
                _ when type == typeof(Guid) => Guid.Parse(raw),
                _ when type == typeof(DateTime) => DateTime.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                _ when type == typeof(DateTimeOffset) => DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                _ when type == typeof(DateOnly) => DateOnly.Parse(raw, CultureInfo.InvariantCulture),
                _ when type == typeof(TimeOnly) => TimeOnly.Parse(raw, CultureInfo.InvariantCulture),
                _ when type == typeof(TimeSpan) => TimeSpan.Parse(raw, CultureInfo.InvariantCulture),
                _ when type.IsEnum => Enum.Parse(type, raw),
                _ => throw new PermanentEntityUpdateException($"{property.Name} has type {type.Name}, which update requests don't support."),
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            throw new PermanentEntityUpdateException($"'{raw}' isn't a valid {type.Name} for {property.Name}.");
        }

        var converter = property.GetValueConverter() ?? property.FindTypeMapping()?.Converter;
        return converter is null ? value : converter.ConvertToProvider(value);
    }
}
