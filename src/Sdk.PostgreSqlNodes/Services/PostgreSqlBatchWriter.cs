namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

/// <summary>
/// <see cref="IPostgreSqlBatchWriter" />: one session and one transaction per batch, errors without values.
/// </summary>
internal sealed class PostgreSqlBatchWriter(IPostgreSqlSessionFactory sessionFactory) : IPostgreSqlBatchWriter
{
    /// <summary>Rows sent to the server in one round trip.</summary>
    internal const int RowsPerRoundTrip = 500;

    /// <inheritdoc />
    public async Task WriteAsync(PostgreSqlServerSettings settings, PostgreSqlBatch batch,
        CancellationToken cancellationToken = default)
    {
        var phase = PostgreSqlWritePhase.Connect;
        var firstRow = 0;
        try
        {
            await using var session = await sessionFactory.OpenAsync(settings, cancellationToken).ConfigureAwait(false);

            phase = PostgreSqlWritePhase.Write;
            try
            {
                for (; firstRow < batch.Rows.Count; firstRow += RowsPerRoundTrip)
                {
                    await session.ExecuteAsync(batch.CommandText,
                            [.. batch.Rows.Skip(firstRow).Take(RowsPerRoundTrip)], cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                var row = session.FailedRow(e);
                await TryRollbackAsync(session).ConfigureAwait(false);

                // The exception ends here: its texts can quote values.
                throw PostgreSqlErrors.Translate(e, phase, batch, firstRow + row);
            }

            phase = PostgreSqlWritePhase.Commit;
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            phase = PostgreSqlWritePhase.Committed;
        }
        catch (Exception) when (phase == PostgreSqlWritePhase.Committed)
        {
            // Closing the connection failed after the commit: the rows are written, so this is no failed batch.
        }
        catch (Exception e) when (e is not PostgreSqlWriteException)
        {
            throw PostgreSqlErrors.Translate(e, phase, batch, null);
        }
    }

    private static async Task TryRollbackAsync(IPostgreSqlSession session)
    {
        try
        {
            // Not cancellable: it is the clean-up of a failed batch.
            await session.RollbackAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A lost connection: the server rolls back on its own, and the first error is the one to report.
        }
    }
}
