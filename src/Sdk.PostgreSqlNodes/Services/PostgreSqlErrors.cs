using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Text;
using Npgsql;

namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

/// <summary>
/// Step of a batch
/// </summary>
internal enum PostgreSqlWritePhase
{
    /// <summary>Opening the connection</summary>
    Connect,

    /// <summary>Executing the statements</summary>
    Write,

    /// <summary>Committing the transaction</summary>
    Commit,

    /// <summary>The transaction is committed</summary>
    Committed
}

/// <summary>
/// Turns a failure of Npgsql into a <see cref="PostgreSqlWriteException" /> whose text is built only from known-safe
/// parts: the SQLSTATE with its condition name, names of the configuration and fixed texts. Message, detail, hint
/// and context of the server are never used; PostgreSQL quotes values in them.
/// </summary>
internal static class PostgreSqlErrors
{
    private static readonly IReadOnlyDictionary<string, string> ConditionNames = typeof(PostgresErrorCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
        .GroupBy(field => (string)field.GetRawConstantValue()!)
        .ToDictionary(group => group.Key, group => group.First().Name);

    public static PostgreSqlWriteException Translate(Exception exception, PostgreSqlWritePhase phase,
        PostgreSqlBatch batch, int? row)
    {
        var text = new StringBuilder(phase switch
        {
            PostgreSqlWritePhase.Connect => "the connection could not be opened: ",
            PostgreSqlWritePhase.Commit => "the commit failed: ",
            _ => "the database refused the batch: "
        });

        if (exception is PostgresException postgres)
        {
            AppendDatabaseError(text, postgres, batch, row);
        }
        else
        {
            text.Append(DescribeClientError(exception));
        }

        text.Append(phase switch
        {
            PostgreSqlWritePhase.Connect => "; nothing was written",
            // The server answered: the transaction is rolled back. No answer: it may have been committed.
            PostgreSqlWritePhase.Commit when exception is not PostgresException =>
                "; it is unknown whether the batch was committed",
            _ => "; the batch was rolled back, no row was written"
        });
        return new PostgreSqlWriteException(text.ToString());
    }

    private static void AppendDatabaseError(StringBuilder text, PostgresException exception, PostgreSqlBatch batch,
        int? row)
    {
        // A trigger chooses SQLSTATE, column and constraint name of the errors it raises, so none of them is taken
        // on trust.
        text.Append("SQLSTATE ");
        if (ConditionNames.TryGetValue(exception.SqlState, out var condition))
        {
            text.Append(exception.SqlState).Append(" (").Append(condition).Append(')');
        }
        else
        {
            text.Append("unknown");
        }

        if (exception.ColumnName is { } column && batch.ColumnNames.Contains(column))
        {
            text.Append(", column '").Append(column).Append('\'');
        }

        if (exception.ConstraintName is { } constraint &&
            exception.SqlState.StartsWith("23", StringComparison.Ordinal) &&
            PostgreSqlWriteStatement.IsValidIdentifier(constraint) &&
            !ContainsValue(batch, constraint))
        {
            text.Append(", constraint '").Append(constraint).Append('\'');
        }

        if (row is { } index)
        {
            text.Append(", row ").Append(index);
        }
    }

    private static bool ContainsValue(PostgreSqlBatch batch, string text)
    {
        return batch.Rows.Any(values => values.Any(value => value != null &&
            (value.Length < 4 ? text == value : text.Contains(value, StringComparison.OrdinalIgnoreCase))));
    }

    private static string DescribeClientError(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            switch (current)
            {
                case SocketException socket:
                    return $"network error {socket.SocketErrorCode}";
                case TimeoutException:
                    return "timeout";
                case AuthenticationException:
                    return "TLS handshake or certificate validation failed";
            }
        }

        return $"client error {exception.GetType().Name}";
    }
}
