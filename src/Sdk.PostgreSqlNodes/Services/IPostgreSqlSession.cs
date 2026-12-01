namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

/// <summary>
/// An open connection with one open transaction
/// </summary>
internal interface IPostgreSqlSession : IAsyncDisposable
{
    /// <summary>Executes the statement once per row, in one round trip.</summary>
    Task ExecuteAsync(string commandText, IReadOnlyList<IReadOnlyList<string?>> rows,
        CancellationToken cancellationToken);

    /// <summary>
    /// Index of the row of the last <see cref="ExecuteAsync" /> that raised the exception, null when unknown.
    /// </summary>
    int? FailedRow(Exception exception);

    /// <summary>Commits the transaction.</summary>
    Task CommitAsync(CancellationToken cancellationToken);

    /// <summary>Rolls the transaction back.</summary>
    Task RollbackAsync();
}

/// <summary>
/// Opens sessions
/// </summary>
internal interface IPostgreSqlSessionFactory
{
    /// <summary>Connects and starts the transaction.</summary>
    Task<IPostgreSqlSession> OpenAsync(PostgreSqlServerSettings settings, CancellationToken cancellationToken);
}
