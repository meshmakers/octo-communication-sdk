using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

/// <summary>
/// <see cref="IPostgreSqlSessionFactory" /> on Npgsql.
/// </summary>
/// <remarks>
/// Connections are not pooled: each session opens its own connection and closes it. So no two tenants can ever share
/// a connection, and no credential stays behind in a process-wide pool.
/// </remarks>
internal sealed class NpgsqlSessionFactory : IPostgreSqlSessionFactory
{
    private const int ConnectTimeoutSeconds = 15;
    private const int CommandTimeoutSeconds = 60;

    /// <inheritdoc />
    public async Task<IPostgreSqlSession> OpenAsync(PostgreSqlServerSettings settings,
        CancellationToken cancellationToken)
    {
        var dataSource = CreateDataSource(settings);
        NpgsqlConnection? connection = null;
        try
        {
            connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            return new NpgsqlSession(dataSource, connection, transaction);
        }
        catch (Exception)
        {
            if (connection is not null)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            await dataSource.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Builds the connection string.
    /// </summary>
    internal static string BuildConnectionString(PostgreSqlServerSettings settings)
    {
        return new NpgsqlConnectionStringBuilder
        {
            Host = settings.Host,
            Port = settings.Port,
            Database = settings.Database,
            Username = settings.Username,
            Password = settings.Password,
            // No default arm that connects: an unknown mode must never end in a weaker one.
            SslMode = settings.TlsMode switch
            {
                PostgreSqlTlsMode.VerifyFull => SslMode.VerifyFull,
                PostgreSqlTlsMode.Require => SslMode.Require,
                PostgreSqlTlsMode.Disable => SslMode.Disable,
                _ => throw new PostgreSqlWriteException("unknown TLS mode")
            },
            // A server that is not authenticated by its certificate must not be able to ask for the clear text
            // password.
            RequireAuth = settings.TlsMode == PostgreSqlTlsMode.VerifyFull
                ? "ScramSHA256,MD5,Password,None"
                : "ScramSHA256,MD5,None",
            GssEncryptionMode = GssEncryptionMode.Disable,
            Pooling = false,
            Enlist = false,
            PersistSecurityInfo = false,
            IncludeErrorDetail = false,
            IncludeFailedBatchedCommand = true,
            // Timestamps without an offset mean UTC, whatever the host or the database default is.
            Timezone = "UTC",
            ApplicationName = "OctoMesh",
            Timeout = ConnectTimeoutSeconds,
            CommandTimeout = CommandTimeoutSeconds
        }.ConnectionString;
    }

    private static NpgsqlDataSource CreateDataSource(PostgreSqlServerSettings settings)
    {
        var builder = new NpgsqlDataSourceBuilder(BuildConnectionString(settings))
        {
            // Name in Npgsql's metrics; without one it is derived from the connection string.
            Name = "PostgreSqlWrite"
        };

        // Npgsql's own logs and traces carry the error texts of the server, which can quote values.
        builder.UseLoggerFactory(NullLoggerFactory.Instance);
        builder.EnableParameterLogging(false);
        builder.ConfigureTracing(options => options
            .ConfigureCommandFilter(_ => false)
            .ConfigureBatchFilter(_ => false)
            .EnablePhysicalOpenTracing(false));

        // Every value is sent as text with the type left to the server, so the type catalog is not needed.
        builder.ConfigureTypeLoading(options => options.EnableTypeLoading(false));
        return builder.Build();
    }
}

/// <summary>
/// <see cref="IPostgreSqlSession" /> on Npgsql.
/// </summary>
internal sealed class NpgsqlSession(
    NpgsqlDataSource dataSource,
    NpgsqlConnection connection,
    NpgsqlTransaction transaction) : IPostgreSqlSession
{
    private IReadOnlyList<NpgsqlBatchCommand> _commands = [];

    /// <inheritdoc />
    public async Task ExecuteAsync(string commandText, IReadOnlyList<IReadOnlyList<string?>> rows,
        CancellationToken cancellationToken)
    {
        _commands = [.. rows.Select(row => CreateCommand(commandText, row))];
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var command in _commands)
        {
            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public int? FailedRow(Exception exception)
    {
        if (exception is PostgresException { BatchCommand: { } failed })
        {
            for (var i = 0; i < _commands.Count; i++)
            {
                if (ReferenceEquals(_commands[i], failed))
                {
                    return i;
                }
            }
        }

        return null;
    }

    /// <inheritdoc />
    public Task CommitAsync(CancellationToken cancellationToken) => transaction.CommitAsync(cancellationToken);

    /// <inheritdoc />
    public Task RollbackAsync() => transaction.RollbackAsync(CancellationToken.None);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync().ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
        await dataSource.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// One statement; every value is a positional text parameter whose type the server decides.
    /// </summary>
    internal static NpgsqlBatchCommand CreateCommand(string commandText, IReadOnlyList<string?> row)
    {
        var command = new NpgsqlBatchCommand(commandText);
        foreach (var value in row)
        {
            command.Parameters.Add(new NpgsqlParameter
            {
                NpgsqlDbType = NpgsqlDbType.Unknown,
                Value = (object?)value ?? DBNull.Value
            });
        }

        return command;
    }
}
