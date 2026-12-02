namespace EntityUpdateRequests.EntityFrameworkCore;

/// <summary>The database-specific SQL the processor needs. <see cref="SqlServerEntityUpdateSqlDialect"/> is used by default.</summary>
public interface IEntityUpdateSqlDialect
{
    /// <summary>Quotes a table, schema or column name, e.g. <c>[Name]</c> on SQL Server.</summary>
    string QuoteIdentifier(string identifier);

    /// <summary>How a parameter is written in SQL and named on the DbParameter, e.g. <c>@name</c>.</summary>
    string ParameterPlaceholder(string name);

    /// <summary>
    /// SQL that selects (all columns of) the oldest pending request and locks it until the transaction ends,
    /// skipping rows other processors have locked instead of waiting for them.
    /// </summary>
    string BuildClaimNextSql(EntityUpdateClaimQuery query);
}

/// <summary>The already-quoted names and parameter placeholders for <see cref="IEntityUpdateSqlDialect.BuildClaimNextSql"/>.</summary>
public sealed record EntityUpdateClaimQuery(
    string Table,
    string IdColumn,
    string IsCompletedColumn,
    string RetryCountColumn,
    string CreationDateColumn,
    string MaxRetriesParameter,
    IReadOnlyList<string> ExcludedIdParameters);

/// <summary>SQL Server (and Azure SQL).</summary>
public sealed class SqlServerEntityUpdateSqlDialect : IEntityUpdateSqlDialect
{
    /// <inheritdoc />
    public string QuoteIdentifier(string identifier) => $"[{identifier.Replace("]", "]]")}]";

    /// <inheritdoc />
    public string ParameterPlaceholder(string name) => "@" + name;

    /// <inheritdoc />
    public string BuildClaimNextSql(EntityUpdateClaimQuery query)
    {
        var exclusion = query.ExcludedIdParameters.Count == 0
            ? string.Empty
            : $" AND {query.IdColumn} NOT IN ({string.Join(", ", query.ExcludedIdParameters)})";

        // UPDLOCK holds the row until the transaction ends; READPAST makes other processors skip it.
        return $"SELECT TOP (1) * FROM {query.Table} WITH (UPDLOCK, READPAST, ROWLOCK) " +
               $"WHERE {query.IsCompletedColumn} = 0 AND {query.RetryCountColumn} < {query.MaxRetriesParameter}{exclusion} " +
               $"ORDER BY {query.CreationDateColumn}";
    }
}
