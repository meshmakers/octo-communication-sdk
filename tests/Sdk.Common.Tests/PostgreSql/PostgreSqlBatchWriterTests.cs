using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Sdk.PostgreSqlNodes;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace Sdk.Common.Tests.PostgreSql;

/// <summary>
/// Commit and rollback with a fake session, and what a failed batch leaves in the execution.
/// </summary>
public class PostgreSqlBatchWriterTests
{
    private const string Password = "fake-postgres-password-42";
    private const string RowValue = "confidential-row-value";

    private static readonly PostgreSqlServerSettings Settings = new()
    {
        Host = "db.example.com", Database = "crm", Username = "writer", Password = Password,
        TlsMode = PostgreSqlTlsMode.VerifyFull
    };

    private readonly IPostgreSqlSessionFactory _factory = A.Fake<IPostgreSqlSessionFactory>();
    private readonly IPostgreSqlSession _session = A.Fake<IPostgreSqlSession>();
    private readonly List<string> _calls = [];

    public PostgreSqlBatchWriterTests()
    {
        A.CallTo(() => _factory.OpenAsync(A<PostgreSqlServerSettings>._, A<CancellationToken>._)).Returns(_session);
        OnExecute(rows => _calls.Add($"execute {rows.Count}"));
        A.CallTo(() => _session.CommitAsync(A<CancellationToken>._)).Invokes(() => _calls.Add("commit"));
        A.CallTo(() => _session.RollbackAsync()).Invokes(() => _calls.Add("rollback"));
        A.CallTo(() => _session.DisposeAsync()).Invokes(() => _calls.Add("dispose"));
        A.CallTo(() => _session.FailedRow(A<Exception>._)).Returns(null);
    }

    [Fact]
    public async Task AllRoundTrips_AreOneTransaction()
    {
        var written = new List<IReadOnlyList<string?>>();
        OnExecute(rows =>
        {
            _calls.Add($"execute {rows.Count}");
            written.AddRange(rows);
        });
        var batch = Batch(1200);

        await new PostgreSqlBatchWriter(_factory).WriteAsync(Settings, batch, TestContext.Current.CancellationToken);

        Assert.Equal(["execute 500", "execute 500", "execute 200", "commit", "dispose"], _calls);
        Assert.Equal(1200, written.Select(row => row[0]).Distinct().Count());
        Assert.Equal(batch.Rows, written);
        A.CallTo(() => _factory.OpenAsync(Settings, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ErrorInALaterRoundTrip_RollsBackAndNamesTheRow()
    {
        var error = Violation();
        var executions = 0;
        OnExecute(_ =>
        {
            if (++executions == 3)
            {
                throw error;
            }
        });
        A.CallTo(() => _session.FailedRow(error)).Returns(100);

        var failure = await Fails();

        Assert.Equal(["rollback", "dispose"], _calls);
        Assert.Contains("SQLSTATE 23514 (CheckViolation), row 1100; the batch was rolled back", failure.Message);
        Assert.Null(failure.InnerException);
        Assert.DoesNotContain(RowValue, failure.ToString());
    }

    [Fact]
    public async Task FailedRollback_KeepsTheFirstError()
    {
        OnExecute(_ => throw Violation());
        A.CallTo(() => _session.RollbackAsync()).Throws(new NpgsqlException(RowValue));

        var failure = await Fails();

        Assert.Contains("23514", failure.Message);
        Assert.Equal(["dispose"], _calls);
        Assert.DoesNotContain(RowValue, failure.ToString());
    }

    [Fact]
    public async Task FailedCommit_FailsTheBatch()
    {
        A.CallTo(() => _session.CommitAsync(A<CancellationToken>._)).Throws(Violation());

        var failure = await Fails(1);

        Assert.StartsWith("the commit failed: SQLSTATE 23514", failure.Message);
        Assert.Equal(["execute 1", "dispose"], _calls);
    }

    [Fact]
    public async Task FailedConnect_WritesNothing()
    {
        A.CallTo(() => _factory.OpenAsync(A<PostgreSqlServerSettings>._, A<CancellationToken>._))
            .Throws(new NpgsqlException($"Host=db;Password={Password}", new TimeoutException(Password)));

        var failure = await Fails(1);

        Assert.Equal("the connection could not be opened: timeout; nothing was written", failure.Message);
        Assert.DoesNotContain(Password, failure.ToString());
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task ErrorWhileClosing_AfterTheCommit_IsNoFailure()
    {
        A.CallTo(() => _session.DisposeAsync()).Throws(new NpgsqlException("x"));

        await new PostgreSqlBatchWriter(_factory).WriteAsync(Settings, Batch(1),
            TestContext.Current.CancellationToken);

        Assert.Equal(["execute 1", "commit"], _calls);
    }

    [Fact]
    public async Task FailedBatch_FailsTheExecution_WithNeitherValueNorPasswordInLogsAndError()
    {
        OnExecute(_ => throw Violation());
        using var harness = new PostgreSqlPipelineHarness(new JsonObject
        {
            ["host"] = "db.example.com", ["port"] = 0, ["database"] = "crm", ["username"] = "writer",
            ["password"] = Password, ["tlsMode"] = 0
        }, services => services.AddSingleton(_factory));

        var outcome = await harness.RunAsync("""
            transformations:
              - type: PostgreSqlWrite@1
                path: $.rows
                serverConfiguration: target-db
                table: customer
                operation: Upsert
                keyColumns: [id]
                columns:
                  - column: id
                    valuePath: $.id
            """, JsonNode.Parse($$"""{"rows":[{"id":"{{RowValue}}"}]}"""));

        Assert.IsType<PostgreSqlWriteException>(outcome.Failure!.InnerException);
        Assert.Null(outcome.Failure.InnerException.InnerException);
        Assert.Contains("Error executing node", harness.Logs);
        foreach (var text in new[] { harness.Logs, outcome.FailureText })
        {
            Assert.Contains("23514", text);
            Assert.DoesNotContain(RowValue, text);
            Assert.DoesNotContain(Password, text);
        }
    }

    [Theory]
    [InlineData("'); DROP TABLE customer; --")]
    [InlineData("$1")]
    [InlineData("\" OR 1=1")]
    public void Values_AreOnlyParameters(string value)
    {
        const string sql = "INSERT INTO \"customer\" (\"id\", \"name\") VALUES ($1, $2)";

        var command = NpgsqlSession.CreateCommand(sql, [value, null]);

        Assert.Equal(sql, command.CommandText);
        Assert.Equal([value, DBNull.Value], command.Parameters.Select(parameter => parameter.Value!));
        Assert.All(command.Parameters, parameter =>
        {
            Assert.Equal(NpgsqlDbType.Unknown, parameter.NpgsqlDbType);
            Assert.Equal("", parameter.ParameterName);
        });
    }

    private async Task<PostgreSqlWriteException> Fails(int rows = 1200) =>
        await Assert.ThrowsAsync<PostgreSqlWriteException>(() => new PostgreSqlBatchWriter(_factory)
            .WriteAsync(Settings, Batch(rows), TestContext.Current.CancellationToken));

    private void OnExecute(Action<IReadOnlyList<IReadOnlyList<string?>>> action) =>
        A.CallTo(() => _session.ExecuteAsync(A<string>._, A<IReadOnlyList<IReadOnlyList<string?>>>._,
                A<CancellationToken>._))
            .Invokes((string _, IReadOnlyList<IReadOnlyList<string?>> rows, CancellationToken _) => action(rows));

    private static PostgresException Violation() => new($"bad {RowValue}", "ERROR", "ERROR", "23514",
        detail: $"Failing row contains ({RowValue})", where: RowValue);

    private static PostgreSqlBatch Batch(int rows) =>
        new("INSERT", ["id"], [.. Enumerable.Range(0, rows).Select(i => (IReadOnlyList<string?>)[$"{RowValue}-{i}"])]);
}
