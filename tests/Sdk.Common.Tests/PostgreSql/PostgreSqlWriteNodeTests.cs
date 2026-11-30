using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Nodes.Loads;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Sdk.Common.Tests.PostgreSql;

/// <summary>
/// <c>PostgreSqlWrite@1</c> through the real orchestrator with a fake writer: what reaches the database and what an
/// execution leaves behind.
/// </summary>
public class PostgreSqlWriteNodeTests
{
    private const string Password = "fake-postgres-password-42";
    private const string RowValue = "confidential-row-value";

    private const string Yaml = """
        transformations:
          - type: PostgreSqlWrite@1
            path: $.rows
            serverConfiguration: target-db
            table: sales.customer
            operation: Upsert
            keyColumns: [id]
            columns:
              - column: id
                valuePath: $.id
              - column: region
                value: north
              - column: amount
                valuePath: nested.amount
                dbType: Numeric
        """;

    private readonly IPostgreSqlBatchWriter _writer = A.Fake<IPostgreSqlBatchWriter>();
    private readonly List<(PostgreSqlServerSettings Settings, PostgreSqlBatch Batch)> _written = [];

    public PostgreSqlWriteNodeTests()
    {
        A.CallTo(() => _writer.WriteAsync(A<PostgreSqlServerSettings>._, A<PostgreSqlBatch>._,
                A<CancellationToken>._))
            .Invokes((PostgreSqlServerSettings settings, PostgreSqlBatch batch, CancellationToken _) =>
                _written.Add((settings, batch)));
    }

    [Fact]
    public async Task Array_IsOneBatch_WithConstantsAndPathValues()
    {
        var outcome = await RunAsync("""{"rows":[{"id":1,"nested":{"amount":12.50}},{"id":"2"}]}""");

        Assert.Null(outcome.Failure);
        var (settings, batch) = Assert.Single(_written);
        Assert.Equal("db.example.com", settings.Host);
        Assert.Equal(5432, settings.Port);
        Assert.Equal(Password, settings.Password);
        Assert.Equal(PostgreSqlTlsMode.VerifyFull, settings.TlsMode);
        Assert.Equal(["id", "region", "amount"], batch.ColumnNames);
        Assert.Contains("VALUES ($1, $2, CAST($3 AS numeric))", batch.CommandText);
        Assert.Equal([["1", "north", "12.50"], ["2", "north", null]], batch.Rows);
    }

    [Fact]
    public async Task Object_IsOneRow()
    {
        var outcome = await RunAsync("""{"rows":{"id":1}}""");

        Assert.Null(outcome.Failure);
        Assert.Equal([["1", "north", null]], Assert.Single(_written).Batch.Rows);
    }

    [Fact]
    public async Task ElementKinds_AreSentAsText()
    {
        var outcome = await RunAsync(
            """{"rows":[{"id":true,"nested":{"amount":{"a":["ü",1]}}},{"id":1e3,"nested":{"amount":[1,2]}}]}""");

        Assert.Null(outcome.Failure);
        Assert.Equal([["true", "north", """{"a":["ü",1]}"""], ["1e3", "north", "[1,2]"]],
            Assert.Single(_written).Batch.Rows);
    }

    [Fact]
    public async Task EmptyArray_DoesNotCallTheWriter()
    {
        var outcome = await RunAsync("""{"rows":[]}""");

        Assert.Null(outcome.Failure);
        Assert.Empty(_written);
    }

    [Theory]
    [InlineData("""{"rows":[{"id":1},{"id":null}]}""", "row 1: key column 'id' has no value")]
    [InlineData("""{"rows":[{"id":1},{}]}""", "row 1: key column 'id' has no value")]
    [InlineData("""{"rows":[{"id":1},"confidential-row-value"]}""", "row 1 is not an object")]
    [InlineData("""{"rows":"confidential-row-value"}""", "neither an array nor an object")]
    [InlineData("""{"rows":null}""", "neither an array nor an object")]
    [InlineData("""{}""", "neither an array nor an object")]
    [InlineData("""{"rows":[{"id":{"isSet":true}}]}""", "is a Secret attribute")]
    public async Task RowsThatCannotBeWritten_FailBeforeAnythingIsWritten(string data, string expected)
    {
        var outcome = await RunAsync(data);

        Assert.Contains(expected, outcome.FailureText);
        Assert.DoesNotContain(RowValue, outcome.FailureText);
        Assert.Empty(_written);
    }

    [Fact]
    public async Task Delete_NeedsOnlyTheKeyColumns()
    {
        var outcome = await RunAsync("""{"rows":[{"id":1,"nested":{"amount":{"isSet":true}}}]}""",
            Yaml.Replace("Upsert", "Delete"));

        Assert.Null(outcome.Failure);
        var batch = Assert.Single(_written).Batch;
        Assert.StartsWith("DELETE FROM", batch.CommandText);
        Assert.Equal([["1"]], batch.Rows);
    }

    [Theory]
    [InlineData("path: $.rows", "path: $.rows[*]")]
    [InlineData("path: $.rows", "path: ''")]
    [InlineData("valuePath: $.id", "valuePath: $..id")]
    [InlineData("valuePath: $.id", "valuePath: '$.['")]
    [InlineData("operation: Upsert", "operation:")]
    [InlineData("value: north", "value:")]
    [InlineData("value: north", "value: [a]")]
    [InlineData("serverConfiguration: target-db", "serverConfiguration: other")]
    [InlineData("serverConfiguration: target-db", "serverConfiguration:")]
    [InlineData("table: sales.customer", "table:")]
    public async Task InvalidConfiguration_FailsTheExecution(string valid, string invalid)
    {
        var outcome = await RunAsync("""{"rows":[{"id":1}]}""", Yaml.Replace(valid, invalid));

        Assert.NotNull(outcome.Failure);
        Assert.Contains("PostgreSqlWrite@1 failed", outcome.FailureText);
        Assert.Empty(_written);
    }

    [Fact]
    public async Task DryRun_WritesNothing_AndRecordsNoValue()
    {
        using var harness = Harness();
        var outcome = await harness.RunAsync(Yaml,
            JsonNode.Parse($$"""{"rows":[{"id":"{{RowValue}}"}]}"""), dryRun: true);

        Assert.Null(outcome.Failure);
        Assert.Empty(_written);
        var intent = JsonNode.Parse(outcome.Intent!)!;
        Assert.Equal("db.example.com", intent["host"]!.GetValue<string>());
        Assert.Equal("sales.customer", intent["table"]!.GetValue<string>());
        Assert.Equal("Upsert", intent["operation"]!.GetValue<string>());
        Assert.Equal(1, intent["rowCount"]!.GetValue<int>());
        Assert.DoesNotContain(RowValue, outcome.Intent);
        Assert.DoesNotContain("north", outcome.Intent);
        Assert.DoesNotContain(Password, outcome.Intent);
        Assert.DoesNotContain(Password, outcome.DebugText);
    }

    [Fact]
    public async Task DryRun_StillReportsRowsThatCannotBeWritten()
    {
        using var harness = Harness();
        var outcome = await harness.RunAsync(Yaml, JsonNode.Parse("""{"rows":[{}]}"""), dryRun: true);

        Assert.Contains("key column 'id' has no value", outcome.FailureText);
        Assert.Null(outcome.Intent);
    }

    [Fact]
    public async Task UnexpectedError_IsReportedWithoutItsText()
    {
        A.CallTo(() => _writer.WriteAsync(A<PostgreSqlServerSettings>._, A<PostgreSqlBatch>._,
                A<CancellationToken>._))
            .Throws(new InvalidOperationException($"outer {RowValue}", new FormatException(Password)));
        using var harness = Harness();

        var outcome = await harness.RunAsync(Yaml, JsonNode.Parse("""{"rows":[{"id":1}]}"""));

        Assert.Contains("unexpected error InvalidOperationException", outcome.FailureText);
        Assert.DoesNotContain(RowValue, outcome.FailureText + harness.Logs);
        Assert.DoesNotContain(Password, outcome.FailureText + harness.Logs);
    }

    [Fact]
    public async Task SuccessfulRun_LeavesNoValueAndNoPasswordInTheLogs()
    {
        using var harness = Harness();
        var outcome = await harness.RunAsync(Yaml, JsonNode.Parse($$"""{"rows":[{"id":"{{RowValue}}"}]}"""));

        Assert.Null(outcome.Failure);
        Assert.Contains("PostgreSqlWrite: Upsert of 1 row(s)", harness.Logs);
        Assert.DoesNotContain(RowValue, harness.Logs);
        Assert.DoesNotContain(Password, harness.Logs);
        Assert.DoesNotContain(Password, outcome.Result!);
    }

    [Fact]
    public async Task Password_IsRegisteredAsSecret()
    {
        const string yaml = Yaml + """

              - type: Logger@1
                messagePath: $.echo
            """;
        using var harness = Harness();

        await harness.RunAsync(yaml, new JsonObject { ["rows"] = new JsonArray(), ["echo"] = $"was {Password}" });

        Assert.Contains("was ***", harness.Logs);
        Assert.DoesNotContain(Password, harness.Logs);
    }

    [Theory]
    [InlineData("host", null)]
    [InlineData("host", "db1,db2")]
    [InlineData("host", "/var/run/postgresql")]
    [InlineData("host", "db:5433")]
    [InlineData("host", "db;Password=x")]
    [InlineData("port", -1)]
    [InlineData("port", 65536)]
    [InlineData("port", 70000)]
    [InlineData("port", "text")]
    [InlineData("database", null)]
    [InlineData("username", "")]
    [InlineData("password", null)]
    [InlineData("password", " ")]
    [InlineData("tlsMode", null)]
    [InlineData("tlsMode", 3)]
    [InlineData("tlsMode", -1)]
    [InlineData("tlsMode", "VerifyFull")]
    public async Task InvalidServerConfiguration_FailsWithoutThePassword(string property, object? value)
    {
        var configuration = Configuration();
        configuration[property] = JsonValue.Create(value);
        using var harness = Harness(configuration);

        var outcome = await harness.RunAsync(Yaml, JsonNode.Parse("""{"rows":[{"id":1}]}"""));

        Assert.Contains("server configuration 'target-db'", outcome.FailureText);
        Assert.DoesNotContain(Password, outcome.FailureText + harness.Logs);
        Assert.Empty(_written);
    }

    [Fact]
    public async Task ValidPort_IsTaken()
    {
        var configuration = Configuration();
        configuration["port"] = 65535;

        Assert.Equal(65535, (await ResolveAsync(configuration)).Port);
    }

    /// <summary>The numbers of the CK enum, read from the raw configuration JSON.</summary>
    [Theory]
    [InlineData(0, SslMode.VerifyFull)]
    [InlineData(1, SslMode.Require)]
    [InlineData(2, SslMode.Disable)]
    public async Task TlsModeNumber_IsMappedToTheSslMode(int number, SslMode expected)
    {
        var configuration = Configuration();
        configuration["tlsMode"] = number;

        var settings = await ResolveAsync(configuration);

        Assert.Equal(expected,
            new NpgsqlConnectionStringBuilder(NpgsqlSessionFactory.BuildConnectionString(settings)).SslMode);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("tlsMode")]
    public async Task MissingProperty_FailsBeforeConnecting(string property)
    {
        var configuration = Configuration();
        configuration.Remove(property);
        using var harness = Harness(configuration);

        var outcome = await harness.RunAsync(Yaml, JsonNode.Parse("""{"rows":[{"id":1}]}"""));

        Assert.Contains("is missing or not valid", outcome.FailureText);
        Assert.Empty(_written);
    }

    private async Task<PostgreSqlServerSettings> ResolveAsync(JsonObject configuration)
    {
        using var harness = Harness(configuration);
        var outcome = await harness.RunAsync(Yaml, JsonNode.Parse("""{"rows":[{"id":1}]}"""));
        Assert.Null(outcome.Failure);
        return Assert.Single(_written).Settings;
    }

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    public async Task UnsetPort_IsTheDefaultPort(string json)
    {
        var configuration = Configuration();
        configuration["port"] = JsonNode.Parse(json);

        Assert.Equal(5432, (await ResolveAsync(configuration)).Port);
    }

    [Fact]
    public async Task JsonDefinition_WithTypedConstants_IsWritten()
    {
        using var harness = Harness();
        var definition = await harness.Services.GetRequiredService<IJsonPipelineConfigurationSerializer>()
            .DeserializeAsync("""
                {"transformations":[{"type":"PostgreSqlWrite@1","serverConfiguration":"target-db","table":"t",
                 "operation":1,"keyColumns":["a","b"],
                 "columns":[{"column":"a","value":5},{"column":"b","value":true}]}]}
                """);

        var outcome = await harness.RunAsync(definition, new JsonObject());

        Assert.Null(outcome.Failure);
        var batch = Assert.Single(_written).Batch;
        Assert.StartsWith("DELETE FROM", batch.CommandText);
        Assert.Equal([["5", "true"]], batch.Rows);
    }

    [Fact]
    public void Schema_ListsTheNodeAsLoadNode()
    {
        using var harness = Harness();
        var descriptor = harness.Services.GetRequiredService<INodeSchemaRegistry>()
            .GetDescriptor(PostgreSqlWriteNode.QualifiedName);

        Assert.NotNull(descriptor);
        Assert.Equal("Load", descriptor.Category);
        var schema = JsonNode.Parse(descriptor.ConfigurationSchemaJson)!;
        var required = schema["required"]!.AsArray().Select(name => name!.GetValue<string>()).ToList();
        Assert.Contains("serverConfiguration", required);
        Assert.Contains("table", required);
        Assert.Contains("operation", required);
    }

    private async Task<PostgreSqlPipelineHarness.Outcome> RunAsync(string data, string yaml = Yaml)
    {
        using var harness = Harness();
        return await harness.RunAsync(yaml, JsonNode.Parse(data));
    }

    private PostgreSqlPipelineHarness Harness(JsonObject? configuration = null) =>
        new(configuration ?? Configuration(), services => services.AddSingleton(_writer));

    // The shape the adapter gets: the serialized entity with camelCase properties.
    private static JsonObject Configuration() => new()
    {
        ["rtId"] = "000000000000000000000001",
        ["host"] = "db.example.com",
        ["database"] = "crm",
        ["username"] = "writer",
        ["password"] = Password,
        ["tlsMode"] = 0
    };
}
