using System.Net.Sockets;
using System.Security.Authentication;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;
using Npgsql;

namespace Sdk.Common.Tests.PostgreSql;

/// <summary>
/// The error text is built from known-safe parts, whatever the server puts into its error fields.
/// </summary>
public class PostgreSqlErrorsTests
{
    private const string RowValue = "confidential_row_value";

    private static readonly PostgreSqlBatch Batch = new("INSERT", ["id", "name"], [["1", RowValue]]);

    [Fact]
    public void ServerError_NamesStateConditionColumnConstraintAndRow_ButNoServerText()
    {
        var error = PostgreSqlErrors.Translate(
            Server("23505", column: "name", constraint: "customer_name_key"), PostgreSqlWritePhase.Write, Batch, 3);

        Assert.Equal(
            "the database refused the batch: SQLSTATE 23505 (UniqueViolation), column 'name', " +
            "constraint 'customer_name_key', row 3; the batch was rolled back, no row was written", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(RowValue, error.ToString());
    }

    [Theory]
    [InlineData("column")]
    [InlineData("constraint")]
    [InlineData("state")]
    public void TriggerThatPutsAValueIntoAnErrorField_DoesNotLeakIt(string field)
    {
        var exception = field switch
        {
            "column" => Server("23514", column: RowValue),
            "constraint" => Server("23514", constraint: $"prefix_{RowValue}"),
            _ => Server("AB12X")
        };

        var error = PostgreSqlErrors.Translate(exception, PostgreSqlWritePhase.Write, Batch, null);

        Assert.DoesNotContain(RowValue, error.Message);
        Assert.DoesNotContain("AB12X", error.Message);
    }

    [Fact]
    public void ConstraintNameOutsideClass23_IsLeftOut()
    {
        var error = PostgreSqlErrors.Translate(Server("P0001", constraint: "anything"), PostgreSqlWritePhase.Write,
            Batch, null);

        Assert.Contains("P0001 (RaiseException)", error.Message);
        Assert.DoesNotContain("anything", error.Message);
    }

    [Fact]
    public void ClientErrors_AreDescribedWithoutTheirText()
    {
        const string secretText = "Password=secret;Host=db";

        Assert.Contains("network error ConnectionRefused", Client(new NpgsqlException(secretText,
            new SocketException((int)SocketError.ConnectionRefused))));
        Assert.Contains("timeout", Client(new NpgsqlException(secretText, new TimeoutException(secretText))));
        Assert.Contains("TLS", Client(new NpgsqlException(secretText, new AuthenticationException(secretText))));
        Assert.Contains("client error InvalidOperationException", Client(new InvalidOperationException(secretText)));

        string Client(Exception exception)
        {
            var error = PostgreSqlErrors.Translate(exception, PostgreSqlWritePhase.Connect, Batch, null);
            Assert.DoesNotContain("secret", error.ToString());
            Assert.EndsWith("; nothing was written", error.Message);
            return error.Message;
        }
    }

    [Fact]
    public void LostConnectionDuringCommit_SaysThatTheOutcomeIsUnknown()
    {
        var lost = PostgreSqlErrors.Translate(new NpgsqlException("x", new IOException("x")),
            PostgreSqlWritePhase.Commit, Batch, null);
        var refused = PostgreSqlErrors.Translate(Server("23503"), PostgreSqlWritePhase.Commit, Batch, null);

        Assert.EndsWith("it is unknown whether the batch was committed", lost.Message);
        Assert.EndsWith("the batch was rolled back, no row was written", refused.Message);
    }

    [Theory]
    [InlineData("08006")]
    [InlineData("08P01")]
    [InlineData("40003")]
    [InlineData("57P01")]
    [InlineData("57P02")]
    [InlineData("57P03")]
    public void LostBackendReportedDuringCommit_SaysThatTheOutcomeIsUnknown(string state)
    {
        var commit = PostgreSqlErrors.Translate(Server(state), PostgreSqlWritePhase.Commit, Batch, null);
        var write = PostgreSqlErrors.Translate(Server(state), PostgreSqlWritePhase.Write, Batch, null);

        Assert.EndsWith("it is unknown whether the batch was committed", commit.Message);
        Assert.EndsWith("the batch was rolled back, no row was written", write.Message);
    }

    [Theory]
    [InlineData("abcd", "x_abcd", false)]
    [InlineData("abc", "abc", false)]
    [InlineData("a", "customer_name_key", true)]
    public void ConstraintNameWithAValue_IsLeftOut_AShortValueOnlyAsTheWholeName(string value, string constraint,
        bool named)
    {
        var error = PostgreSqlErrors.Translate(Server("23514", constraint: constraint), PostgreSqlWritePhase.Write,
            new PostgreSqlBatch("INSERT", ["id"], [[value]]), null);

        Assert.Equal(named, error.Message.Contains(constraint, StringComparison.Ordinal));
    }

    private static PostgresException Server(string state, string? column = null, string? constraint = null)
    {
        return new PostgresException($"duplicate {RowValue}", "ERROR", "ERROR", state,
            detail: $"Key (name)=({RowValue})", hint: RowValue, where: $"unnamed portal parameter = '{RowValue}'",
            columnName: column, constraintName: constraint);
    }
}
