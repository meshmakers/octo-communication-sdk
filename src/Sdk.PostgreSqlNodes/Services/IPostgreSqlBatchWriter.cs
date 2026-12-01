namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

/// <summary>
/// Rows to write in one transaction
/// </summary>
/// <param name="CommandText">Statement with positional parameters, executed once per row</param>
/// <param name="ColumnNames">Column of each parameter</param>
/// <param name="Rows">Text form of the parameter values per row; null is SQL NULL</param>
public sealed record PostgreSqlBatch(
    string CommandText,
    IReadOnlyList<string> ColumnNames,
    IReadOnlyList<IReadOnlyList<string?>> Rows)
{
    /// <summary>
    /// Without rows on purpose: a record prints every property.
    /// </summary>
    public override string ToString() => $"PostgreSqlBatch {{ Rows = {Rows.Count} }}";
}

/// <summary>
/// Writes a batch of rows to a PostgreSQL server
/// </summary>
public interface IPostgreSqlBatchWriter
{
    /// <summary>
    /// Executes the statement for every row in one transaction: all rows are committed or none.
    /// </summary>
    /// <param name="settings">Connection settings</param>
    /// <param name="batch">The rows</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="PostgreSqlWriteException">The batch failed; the message holds no credential and is built
    /// without row values, within the limits stated in docs/postgresql-write.md</exception>
    Task WriteAsync(PostgreSqlServerSettings settings, PostgreSqlBatch batch,
        CancellationToken cancellationToken = default);
}
