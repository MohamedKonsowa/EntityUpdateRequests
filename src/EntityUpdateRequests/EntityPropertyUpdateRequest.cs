using System.Globalization;

namespace EntityUpdateRequests;

/// <summary>One property change inside an <see cref="EntityUpdateRequest"/>.</summary>
public sealed class EntityPropertyUpdateRequest
{
    /// <summary>The C# property name on the target entity (not the column name).</summary>
    public string ToBeUpdatedPropertyName { get; set; } = string.Empty;

    /// <summary>
    /// The value as invariant-culture text (dates as ISO 8601 round-trip strings), so it parses the same on any server.
    /// Null sets a nullable property to null (<see cref="RequestUpdateValueMode.Overwrite"/> only).
    /// </summary>
    public string? NewValue { get; set; }

    /// <summary>How <see cref="NewValue"/> is combined with the current value.</summary>
    public RequestUpdateValueMode RequestUpdateValueMode { get; set; }

    /// <summary>Sets the property to <paramref name="value"/>.</summary>
    public static EntityPropertyUpdateRequest Overwrite(string propertyName, object? value) => Create(propertyName, value, RequestUpdateValueMode.Overwrite);

    /// <summary>Adds <paramref name="amount"/> to the property.</summary>
    public static EntityPropertyUpdateRequest Increment(string propertyName, object amount) => Create(propertyName, amount, RequestUpdateValueMode.Increment);

    /// <summary>Subtracts <paramref name="amount"/> from the property.</summary>
    public static EntityPropertyUpdateRequest Decrement(string propertyName, object amount) => Create(propertyName, amount, RequestUpdateValueMode.Decrement);

    /// <summary>Sets the property to <paramref name="value"/> if that's larger (or the property is null).</summary>
    public static EntityPropertyUpdateRequest Maximum(string propertyName, object value) => Create(propertyName, value, RequestUpdateValueMode.Maximum);

    /// <summary>Sets the property to <paramref name="value"/> if that's smaller (or the property is null).</summary>
    public static EntityPropertyUpdateRequest Minimum(string propertyName, object value) => Create(propertyName, value, RequestUpdateValueMode.Minimum);

    /// <summary>Creates a property change with the value written as invariant-culture text.</summary>
    public static EntityPropertyUpdateRequest Create(string propertyName, object? value, RequestUpdateValueMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        if (value is null && mode != RequestUpdateValueMode.Overwrite)
            throw new ArgumentNullException(nameof(value), $"{mode} needs a value.");

        return new EntityPropertyUpdateRequest
        {
            ToBeUpdatedPropertyName = propertyName,
            NewValue = FormatValue(value),
            RequestUpdateValueMode = mode,
        };
    }

    /// <summary>Writes a value the way the processor expects to read it.</summary>
    public static string? FormatValue(object? value) => value switch
    {
        null => null,
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly t => t.ToString("O", CultureInfo.InvariantCulture),
        Enum e => e.ToString(),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
