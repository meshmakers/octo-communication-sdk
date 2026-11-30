using System.Text.RegularExpressions;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Nodes.Loads;

namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

/// <summary>
/// The SQL of one node configuration. The text consists of fixed keywords, validated and quoted identifiers and
/// positional parameters; row values and constants are never part of it.
/// </summary>
internal sealed partial class PostgreSqlWriteStatement
{
    private PostgreSqlWriteStatement(string commandText, string table, IReadOnlyList<PostgreSqlWriteColumn> columns,
        IReadOnlySet<string> keyColumns)
    {
        CommandText = commandText;
        Table = table;
        Columns = columns;
        KeyColumns = keyColumns;
    }

    /// <summary>The statement; parameter <c>$n</c> is the n-th entry of <see cref="Columns" />.</summary>
    public string CommandText { get; }

    /// <summary>The quoted table name.</summary>
    public string Table { get; }

    /// <summary>The columns that take part in the statement, in parameter order.</summary>
    public IReadOnlyList<PostgreSqlWriteColumn> Columns { get; }

    /// <summary>Names of the key columns.</summary>
    public IReadOnlySet<string> KeyColumns { get; }

    /// <summary>
    /// True for a plain identifier: ASCII letters, digits, '_' and '$', not starting with a digit or '$', at most 63
    /// characters (PostgreSQL would silently cut a longer one).
    /// </summary>
    public static bool IsValidIdentifier(string? identifier) =>
        identifier != null && IdentifierRegex().IsMatch(identifier);

    /// <summary>
    /// Validates the configuration and builds the statement.
    /// </summary>
    /// <param name="c">The node configuration</param>
    /// <exception cref="PostgreSqlWriteException">The configuration is not valid</exception>
    public static PostgreSqlWriteStatement Build(PostgreSqlWriteNodeConfiguration c)
    {
        var table = QuoteTable(c.Table);

        if (c.Operation is not { } operation || !Enum.IsDefined(operation))
        {
            throw new PostgreSqlWriteException("operation must be Upsert or Delete");
        }

        if (c.Columns is null || c.Columns.Count == 0)
        {
            throw new PostgreSqlWriteException("columns is not set");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var column in c.Columns)
        {
            ValidateColumn(column, index);
            if (!names.Add(column.Column!))
            {
                throw new PostgreSqlWriteException($"column '{column.Column}' is listed more than once");
            }

            index++;
        }

        if (c.KeyColumns is null || c.KeyColumns.Count == 0)
        {
            throw new PostgreSqlWriteException("keyColumns is not set");
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in c.KeyColumns)
        {
            if (!IsValidIdentifier(key))
            {
                throw new PostgreSqlWriteException("keyColumns contains an entry that is not a valid column name");
            }

            if (!names.Contains(key))
            {
                throw new PostgreSqlWriteException($"key column '{key}' is not listed in columns");
            }

            if (!keys.Add(key))
            {
                throw new PostgreSqlWriteException($"key column '{key}' is listed more than once");
            }
        }

        // Delete addresses rows by key only, so the columns list of the upsert can be reused as it is.
        var columns = operation == PostgreSqlWriteOperation.Delete
            ? c.Columns.Where(column => keys.Contains(column.Column!)).ToList()
            : c.Columns.ToList();

        var sql = operation == PostgreSqlWriteOperation.Delete
            ? BuildDelete(table, columns)
            : BuildUpsert(table, columns, keys);
        return new PostgreSqlWriteStatement(sql, table, columns, keys);
    }

    private static string BuildUpsert(string table, List<PostgreSqlWriteColumn> columns, HashSet<string> keys)
    {
        var insertColumns = string.Join(", ", columns.Select(column => Quote(column.Column!)));
        var values = string.Join(", ", columns.Select(Parameter));
        var conflict = string.Join(", ",
            columns.Where(column => keys.Contains(column.Column!)).Select(column => Quote(column.Column!)));
        var updates = columns.Where(column => !keys.Contains(column.Column!))
            .Select(column => $"{Quote(column.Column!)} = EXCLUDED.{Quote(column.Column!)}").ToList();
        var action = updates.Count == 0 ? "DO NOTHING" : $"DO UPDATE SET {string.Join(", ", updates)}";

        // The alias keeps a table that is itself named "excluded" apart from the EXCLUDED row.
        return $"INSERT INTO {table} AS \"target\" ({insertColumns}) VALUES ({values}) ON CONFLICT ({conflict}) {action}";
    }

    private static string BuildDelete(string table, List<PostgreSqlWriteColumn> columns)
    {
        var condition = string.Join(" AND ",
            columns.Select((column, i) => $"{Quote(column.Column!)} = {Parameter(column, i)}"));
        return $"DELETE FROM {table} WHERE {condition}";
    }

    private static string Parameter(PostgreSqlWriteColumn column, int index)
    {
        return column.DbType is { } type ? $"CAST(${index + 1} AS {SqlType(type)})" : $"${index + 1}";
    }

    // A closed list: no text of the configuration becomes part of the statement.
    private static string SqlType(PostgreSqlColumnType type) => type switch
    {
        PostgreSqlColumnType.Text => "text",
        PostgreSqlColumnType.Boolean => "boolean",
        PostgreSqlColumnType.Integer => "integer",
        PostgreSqlColumnType.BigInt => "bigint",
        PostgreSqlColumnType.Numeric => "numeric",
        PostgreSqlColumnType.DoublePrecision => "double precision",
        PostgreSqlColumnType.Uuid => "uuid",
        PostgreSqlColumnType.Date => "date",
        PostgreSqlColumnType.Time => "time",
        PostgreSqlColumnType.Timestamp => "timestamp",
        PostgreSqlColumnType.TimestampTz => "timestamptz",
        PostgreSqlColumnType.Json => "json",
        PostgreSqlColumnType.Jsonb => "jsonb",
        _ => throw new PostgreSqlWriteException("a dbType is not valid")
    };

    private static void ValidateColumn(PostgreSqlWriteColumn? column, int index)
    {
        if (!IsValidIdentifier(column?.Column))
        {
            throw new PostgreSqlWriteException($"columns entry {index} has no valid column name");
        }

        var hasPath = !string.IsNullOrWhiteSpace(column!.ValuePath);
        if (hasPath == column.Value is not null)
        {
            throw new PostgreSqlWriteException(
                $"column '{column.Column}' must have exactly one of value and valuePath");
        }

        if (column.DbType is { } type && !Enum.IsDefined(type))
        {
            throw new PostgreSqlWriteException($"column '{column.Column}' has an unknown dbType");
        }
    }

    private static string QuoteTable(string? table)
    {
        var parts = table?.Split('.') ?? [];
        if (parts.Length is < 1 or > 2 || !parts.All(IsValidIdentifier))
        {
            throw new PostgreSqlWriteException("table must be 'table' or 'schema.table' with valid names");
        }

        return string.Join('.', parts.Select(Quote));
    }

    // The validation leaves nothing to escape; doubling the quote keeps Quote correct on its own.
    private static string Quote(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    // \z, not $: the latter also matches before a trailing line break.
    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_$]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierRegex();
}
