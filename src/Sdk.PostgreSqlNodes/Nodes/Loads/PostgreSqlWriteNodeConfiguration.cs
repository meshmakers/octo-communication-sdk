using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

namespace Meshmakers.Octo.Sdk.PostgreSqlNodes.Nodes.Loads;

/// <summary>
/// What <c>PostgreSqlWrite@1</c> does with the rows.
/// </summary>
public enum PostgreSqlWriteOperation
{
    /// <summary>Insert the row, or update the non-key columns of the row with the same key.</summary>
    Upsert,

    /// <summary>Delete the row with the same key; a row that does not exist is no error.</summary>
    Delete
}

/// <summary>
/// Type a column value is cast to before it is assigned or compared. Without one PostgreSQL takes the type of the
/// column.
/// </summary>
public enum PostgreSqlColumnType
{
    /// <summary><c>text</c></summary>
    Text,

    /// <summary><c>boolean</c></summary>
    Boolean,

    /// <summary><c>integer</c></summary>
    Integer,

    /// <summary><c>bigint</c></summary>
    BigInt,

    /// <summary><c>numeric</c></summary>
    Numeric,

    /// <summary><c>double precision</c></summary>
    DoublePrecision,

    /// <summary><c>uuid</c></summary>
    Uuid,

    /// <summary><c>date</c></summary>
    Date,

    /// <summary><c>time without time zone</c></summary>
    Time,

    /// <summary><c>timestamp without time zone</c></summary>
    Timestamp,

    /// <summary><c>timestamp with time zone</c></summary>
    TimestampTz,

    /// <summary><c>json</c></summary>
    Json,

    /// <summary><c>jsonb</c></summary>
    Jsonb
}

/// <summary>
/// One column of the target table: a constant or a value read from the row.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public record PostgreSqlWriteColumn
{
    /// <summary>Column name, case-sensitive as it is stored in the database.</summary>
    public string? Column { get; set; }

    /// <summary>Constant scalar value. Mutually exclusive with <see cref="ValuePath" />.</summary>
    public object? Value { get; set; }

    /// <summary>
    /// JSONPath relative to the row. Mutually exclusive with <see cref="Value" />. A missing or null value is
    /// written as NULL.
    /// </summary>
    public string? ValuePath { get; set; }

    /// <summary>
    /// Type the value is cast to; unset, PostgreSQL takes the type of the column. Not named "type": the YAML
    /// deserializer reserves that key as node discriminator and skips it everywhere else.
    /// </summary>
    public PostgreSqlColumnType? DbType { get; set; }
}

/// <summary>
/// Configuration of the node that upserts or deletes rows of an external PostgreSQL table. The path selects the
/// rows: an array is one batch in one transaction, an object is one row.
/// </summary>
[NodeName("PostgreSqlWrite", 1)]
public record PostgreSqlWriteNodeConfiguration : PathNodeConfiguration
{
    /// <summary>
    /// Name of the global configuration for the PostgreSQL server (System.Communication/PostgreSqlConfiguration)
    /// </summary>
    [PropertyGroup("Connection", 0)]
    public required string ServerConfiguration { get; set; }

    /// <summary>Target table as <c>table</c> or <c>schema.table</c>, case-sensitive.</summary>
    [PropertyGroup("Connection", 1)]
    public required string Table { get; set; }

    /// <summary>Upsert or Delete; there is no default.</summary>
    [PropertyGroup("Options", 0)]
    public required PostgreSqlWriteOperation? Operation { get; set; }

    /// <summary>Names of the columns that identify a row; each must be listed in <see cref="Columns" />.</summary>
    [PropertyGroup("Data Mapping", 0)]
    public ICollection<string>? KeyColumns { get; set; }

    /// <summary>The columns to write. Delete uses only the key columns and ignores the others.</summary>
    // ReSharper disable once CollectionNeverUpdated.Global
    [PropertyGroup("Data Mapping", 1)]
    public ICollection<PostgreSqlWriteColumn>? Columns { get; set; }
}
