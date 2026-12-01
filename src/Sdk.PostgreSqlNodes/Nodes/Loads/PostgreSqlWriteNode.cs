using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.JsonPath;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Nodes.Loads;

/// <summary>
/// Upserts or deletes rows of an external PostgreSQL table. All rows of one execution are one transaction.
/// </summary>
/// <remarks>
/// A row value or the password leaves the process only as a bound parameter or as connection credential of the
/// configured database: never in a log line, a dry-run intent or an error text. The limits for the constraint name in
/// an error text are in docs/postgresql-write.md.
/// </remarks>
/// <param name="next">Next node in the pipeline</param>
/// <param name="etlContext">The ETL context</param>
/// <param name="batchWriter">Writes the batch</param>
[NodeConfiguration(typeof(PostgreSqlWriteNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class PostgreSqlWriteNode(NodeDelegate next, IEtlContext etlContext, IPostgreSqlBatchWriter batchWriter)
    : IPipelineNode
{
    /// <summary>Qualified node name, also the node type of the dry-run intent.</summary>
    public const string QualifiedName = "PostgreSqlWrite@1";

    private static readonly JsonSerializerOptions JsonColumnOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<PostgreSqlWriteNodeConfiguration>();
        try
        {
            await WriteAsync(c, dataContext, nodeContext).ConfigureAwait(false);
        }
        catch (PostgreSqlWriteException e)
        {
            throw new PostgreSqlWriteException($"[{nodeContext.NodePath}]: {QualifiedName} failed: {e.Message}");
        }
        catch (Exception e)
        {
            // Neither text nor exception is passed on: what fails here handled row values.
            throw new PostgreSqlWriteException(
                $"[{nodeContext.NodePath}]: {QualifiedName} failed: unexpected error {e.GetType().Name}");
        }

        // Outside the try: an error further down the chain is not an error of this node.
        await next(dataContext, nodeContext).ConfigureAwait(false);
    }

    private async Task WriteAsync(PostgreSqlWriteNodeConfiguration c, IDataContext dataContext,
        INodeContext nodeContext)
    {
        var statement = PostgreSqlWriteStatement.Build(c);
        var settings = PostgreSqlServerSettingsResolver.Resolve(etlContext.GlobalConfiguration,
            c.ServerConfiguration, nodeContext);
        var rows = ReadRows(c.Path, dataContext, statement);

        if (nodeContext.PipelineExecutionMode?.IsDryRun == true)
        {
            nodeContext.RecordDryRunIntent(QualifiedName, new
            {
                host = settings.Host,
                port = settings.Port,
                database = settings.Database,
                username = settings.Username,
                table = c.Table,
                operation = c.Operation.ToString(),
                keyColumns = statement.KeyColumns,
                columns = statement.Columns.Select(column => column.Column),
                rowCount = rows.Count
            });
            return;
        }

        if (rows.Count > 0)
        {
            await batchWriter.WriteAsync(settings,
                    new PostgreSqlBatch(statement.CommandText, [.. statement.Columns.Select(column => column.Column!)],
                        rows))
                .ConfigureAwait(false);
        }

        nodeContext.Info("PostgreSqlWrite: {0} of {1} row(s) on table {2}", c.Operation!.Value.ToString(), rows.Count,
            statement.Table);
    }

    /// <summary>
    /// Reads all rows before anything is written, so a row that cannot be written stops the batch before the
    /// connection is opened.
    /// </summary>
    private static List<IReadOnlyList<string?>> ReadRows(string? configuredPath, IDataContext dataContext,
        PostgreSqlWriteStatement statement)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            throw new PostgreSqlWriteException("path is not set");
        }

        var path = NormalizeSinglePath(configuredPath, "path");
        var columns = statement.Columns.Select(column => new ColumnReader(column.Column!,
            column.Value is null ? NormalizeSinglePath(column.ValuePath!, $"column '{column.Column}'") : null,
            column.Value is null ? null : ConstantText(column),
            statement.KeyColumns.Contains(column.Column!))).ToList();

        var rows = new List<IReadOnlyList<string?>>();
        var expected = 1;
        switch (dataContext.GetKind(path))
        {
            case DataKind.Array:
                expected = dataContext.Length(path);
                foreach (var row in dataContext.SelectMatches($"{path}[*]"))
                {
                    using (row)
                    {
                        rows.Add(ReadRow(row, columns, rows.Count));
                    }
                }

                break;
            case DataKind.Object:
                using (var row = dataContext.Select(path))
                {
                    if (row is not null)
                    {
                        rows.Add(ReadRow(row, columns, 0));
                    }
                }

                break;
            default:
                throw new PostgreSqlWriteException($"path '{configuredPath}' is neither an array nor an object");
        }

        // A read that yields fewer rows than the source has would report success and lose data.
        if (rows.Count != expected)
        {
            throw new PostgreSqlWriteException($"read {rows.Count} of {expected} row(s) at path '{configuredPath}'");
        }

        return rows;
    }

    private static string?[] ReadRow(IDataContext row, List<ColumnReader> columns, int rowIndex)
    {
        if (row.GetKind("$") != DataKind.Object)
        {
            throw new PostgreSqlWriteException($"row {rowIndex} is not an object");
        }

        var values = new string?[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            values[i] = column.Path is null ? column.Constant : ReadValue(row, column.Name, column.Path, rowIndex);
            if (column.IsKey && values[i] is null)
            {
                throw new PostgreSqlWriteException(
                    $"row {rowIndex}: key column '{column.Name}' has no value; nothing was written");
            }
        }

        return values;
    }

    /// <summary>
    /// Text form of a value; PostgreSQL converts it to the type of the column. A number keeps its JSON token, so no
    /// culture and no floating point conversion can change it.
    /// </summary>
    private static string? ReadValue(IDataContext row, string columnName, string path, int rowIndex)
    {
        switch (row.GetKind(path))
        {
            case DataKind.Undefined:
            case DataKind.Null:
                return null;
            case DataKind.String:
                return row.Get<string>(path);
            case DataKind.Number:
                return row.Get<JsonNode>(path)?.ToJsonString();
            case DataKind.Boolean:
                return row.Get<bool>(path) ? "true" : "false";
            default:
                if (PipelineSecretValues.IsSecretMarker(row, path))
                {
                    throw new PostgreSqlWriteException(
                        $"row {rowIndex}: column '{columnName}' is a Secret attribute, which reads as a marker; " +
                        "use RevealSecret@1 to write the plaintext");
                }

                return row.Get<JsonNode>(path)?.ToJsonString(JsonColumnOptions);
        }
    }

    /// <summary>
    /// A YAML scalar arrives as string, a JSON scalar as <see cref="JsonElement" />, a value set in code as CLR value.
    /// </summary>
    private static string ConstantText(PostgreSqlWriteColumn column)
    {
        return column.Value switch
        {
            string text => text,
            bool flag => flag ? "true" : "false",
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
            JsonElement { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } element =>
                element.GetRawText(),
            DateTime time => time.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset time => time.ToString("O", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => throw new PostgreSqlWriteException($"column '{column.Column}': value must be a scalar")
        };
    }

    private static string NormalizeSinglePath(string path, string location)
    {
        JsonPathExpression expression;
        string normalized;
        try
        {
            normalized = JsonNodePath.NormalizePathOrRelative(path);
            expression = JsonPathParser.Parse(normalized);
        }
        catch (Exception)
        {
            throw new PostgreSqlWriteException($"{location}: '{path}' is not a valid path");
        }

        // One column holds one value, and the rows are one array or object: a path that selects a set is refused
        // instead of resolving to whichever member comes first.
        if (expression.Segments.Any(segment =>
                segment is WildcardSegment or RecursiveDescentSegment or FilterSegment))
        {
            throw new PostgreSqlWriteException($"{location}: '{path}' selects more than one value");
        }

        return normalized;
    }

    private sealed record ColumnReader(string Name, string? Path, string? Constant, bool IsKey);
}
