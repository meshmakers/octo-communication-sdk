using Meshmakers.Octo.Sdk.PostgreSqlNodes;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Nodes.Loads;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;

namespace Sdk.Common.Tests.PostgreSql;

/// <summary>
/// The SQL text consists of keywords, validated and quoted identifiers and parameters only.
/// </summary>
public class PostgreSqlWriteStatementTests
{
    public static TheoryData<string> BadIdentifiers =>
    [
        "", " ", "a b", "a\"b", "a\"; DROP TABLE x; --", "a;", "a'", "a-b", "1a", "$a", "a\n", "a\0", "ä", "a.b.c",
        "a(", "a--", "\"a\"", new string('a', 64)
    ];

    [Fact]
    public void Upsert_UpdatesTheNonKeyColumns()
    {
        var statement = PostgreSqlWriteStatement.Build(Config());

        Assert.Equal(
            "INSERT INTO \"sales\".\"customer\" AS \"target\" (\"id\", \"tenant\", \"name\") VALUES ($1, $2, CAST($3 AS text)) " +
            "ON CONFLICT (\"id\", \"tenant\") DO UPDATE SET \"name\" = EXCLUDED.\"name\"",
            statement.CommandText);
    }

    [Fact]
    public void Upsert_WithOnlyKeyColumns_DoesNothingOnConflict()
    {
        var statement = PostgreSqlWriteStatement.Build(Config() with
        {
            Table = "customer", KeyColumns = ["id"], Columns = [new PostgreSqlWriteColumn { Column = "id", ValuePath = "$.id" }]
        });

        Assert.Equal("INSERT INTO \"customer\" AS \"target\" (\"id\") VALUES ($1) ON CONFLICT (\"id\") DO NOTHING",
            statement.CommandText);
    }

    [Theory]
    [InlineData("excluded")]
    [InlineData("sales.excluded")]
    public void Upsert_IntoATableNamedExcluded_UsesTheAlias(string table)
    {
        var statement = PostgreSqlWriteStatement.Build(Config() with { Table = table });

        Assert.Contains("\"excluded\" AS \"target\" (", statement.CommandText);
        Assert.EndsWith("DO UPDATE SET \"name\" = EXCLUDED.\"name\"", statement.CommandText);
    }

    [Fact]
    public void Delete_UsesOnlyTheKeyColumns()
    {
        var statement = PostgreSqlWriteStatement.Build(Config() with { Operation = PostgreSqlWriteOperation.Delete });

        Assert.Equal("DELETE FROM \"sales\".\"customer\" WHERE \"id\" = $1 AND \"tenant\" = $2",
            statement.CommandText);
        Assert.Equal(["id", "tenant"], statement.Columns.Select(column => column.Column!));
    }

    [Fact]
    public void Constant_IsNeverPartOfTheStatement()
    {
        var statement = PostgreSqlWriteStatement.Build(Config());

        Assert.DoesNotContain("north", statement.CommandText);
    }

    [Theory]
    [MemberData(nameof(BadIdentifiers))]
    public void Table_ThatIsNoPlainName_IsRefused(string table)
    {
        Assert.Throws<PostgreSqlWriteException>(() =>
            PostgreSqlWriteStatement.Build(Config() with { Table = table }));
    }

    [Theory]
    [MemberData(nameof(BadIdentifiers))]
    public void Schema_ThatIsNoPlainName_IsRefused(string schema)
    {
        Assert.Throws<PostgreSqlWriteException>(() =>
            PostgreSqlWriteStatement.Build(Config() with { Table = $"{schema}.customer" }));
    }

    [Theory]
    [MemberData(nameof(BadIdentifiers))]
    [InlineData("a.b")]
    public void Column_ThatIsNoPlainName_IsRefused(string column)
    {
        Assert.Throws<PostgreSqlWriteException>(() => PostgreSqlWriteStatement.Build(Config() with
        {
            Columns = [.. Config().Columns!, new PostgreSqlWriteColumn { Column = column, ValuePath = "$.x" }]
        }));
    }

    [Theory]
    [MemberData(nameof(BadIdentifiers))]
    public void KeyColumn_ThatIsNoPlainName_IsRefused(string column)
    {
        Assert.Throws<PostgreSqlWriteException>(() =>
            PostgreSqlWriteStatement.Build(Config() with { KeyColumns = [column] }));
    }

    [Fact]
    public void InvalidConfigurations_AreRefused()
    {
        PostgreSqlWriteNodeConfiguration[] invalid =
        [
            Config() with { Table = null! },
            Config() with { Operation = null },
            Config() with { Operation = (PostgreSqlWriteOperation)7 },
            Config() with { Columns = null },
            Config() with { Columns = [] },
            Config() with { Columns = [null!] },
            Config() with { KeyColumns = null },
            Config() with { KeyColumns = [] },
            Config() with { KeyColumns = [null!] },
            Config() with { KeyColumns = ["other"] },
            Config() with { KeyColumns = ["id", "id"] },
            Config() with { Columns = [.. Config().Columns!, new PostgreSqlWriteColumn { Column = "id", ValuePath = "$.b" }] },
            WithColumn(new PostgreSqlWriteColumn { Column = "x" }),
            WithColumn(new PostgreSqlWriteColumn { Column = "x", Value = "a", ValuePath = "$.a" }),
            WithColumn(new PostgreSqlWriteColumn { Column = "x", ValuePath = "$.a", DbType = (PostgreSqlColumnType)99 })
        ];

        Assert.All(invalid, c => Assert.Throws<PostgreSqlWriteException>(() => PostgreSqlWriteStatement.Build(c)));
    }

    [Fact]
    public void EveryColumnType_HasASqlType()
    {
        foreach (var type in Enum.GetValues<PostgreSqlColumnType>())
        {
            var statement = PostgreSqlWriteStatement.Build(
                WithColumn(new PostgreSqlWriteColumn { Column = "x", ValuePath = "$.a", DbType = type }));
            Assert.Contains("CAST($4 AS ", statement.CommandText);
        }
    }

    private static PostgreSqlWriteNodeConfiguration WithColumn(PostgreSqlWriteColumn column) =>
        Config() with { Columns = [.. Config().Columns!, column] };

    private static PostgreSqlWriteNodeConfiguration Config() => new()
    {
        ServerConfiguration = "target-db",
        Table = "sales.customer",
        Operation = PostgreSqlWriteOperation.Upsert,
        KeyColumns = ["id", "tenant"],
        Columns =
        [
            new PostgreSqlWriteColumn { Column = "id", ValuePath = "$.id" },
            new PostgreSqlWriteColumn { Column = "tenant", Value = "north" },
            new PostgreSqlWriteColumn { Column = "name", ValuePath = "$.name", DbType = PostgreSqlColumnType.Text }
        ]
    };
}
