namespace EntityUpdateRequests;

/// <summary>How a property's new value is combined with its current value.</summary>
public enum RequestUpdateValueMode
{
    /// <summary><c>column = value</c>. The last request applied wins, so use it only where order doesn't matter.</summary>
    Overwrite,

    /// <summary><c>column = column + value</c> (numbers).</summary>
    Increment,

    /// <summary><c>column = column - value</c> (numbers).</summary>
    Decrement,

    /// <summary>Keeps the larger of the current value and the new one (numbers and dates). Order-safe for "last ... date" columns.</summary>
    Maximum,

    /// <summary>Keeps the smaller of the current value and the new one (numbers and dates). Order-safe for "first ... date" columns.</summary>
    Minimum,
}
