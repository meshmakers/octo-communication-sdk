using Meshmakers.Octo.Sdk.PostgreSqlNodes;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;
using Npgsql;

namespace Sdk.Common.Tests.PostgreSql;

public class PostgreSqlConnectionStringTests
{
    [Fact]
    public void ConnectionsAreNeverPooledAndNeverEnlist()
    {
        var builder = Build(Settings());

        Assert.False(builder.Pooling);
        Assert.False(builder.Enlist);
        Assert.False(builder.PersistSecurityInfo);
        Assert.False(builder.IncludeErrorDetail);
    }

    [Theory]
    [InlineData(PostgreSqlTlsMode.Disable, SslMode.Disable)]
    [InlineData(PostgreSqlTlsMode.Require, SslMode.Require)]
    [InlineData(PostgreSqlTlsMode.VerifyFull, SslMode.VerifyFull)]
    public void TlsMode_IsMapped(PostgreSqlTlsMode mode, SslMode expected)
    {
        Assert.Equal(expected, Build(Settings() with { TlsMode = mode }).SslMode);
    }

    [Theory]
    [InlineData(PostgreSqlTlsMode.Disable, false)]
    [InlineData(PostgreSqlTlsMode.Require, false)]
    [InlineData(PostgreSqlTlsMode.VerifyFull, true)]
    public void ClearTextPassword_IsOnlySentToAVerifiedServer(PostgreSqlTlsMode mode, bool allowed)
    {
        var methods = Build(Settings() with { TlsMode = mode }).RequireAuth!.Split(',');

        Assert.Equal(allowed, methods.Contains("Password"));
    }

    [Fact]
    public void UnknownTlsMode_IsRefused()
    {
        Assert.Throws<PostgreSqlWriteException>(() => Build(Settings() with { TlsMode = (PostgreSqlTlsMode)3 }));
    }

    [Fact]
    public void SettingsCannotAddConnectionStringKeywords()
    {
        const string injection = "x;Pooling=true;Host=evil;SSL Mode=Disable;'\"";
        var builder = Build(Settings() with
        {
            Password = injection, Username = injection, Database = injection, TlsMode = PostgreSqlTlsMode.VerifyFull
        });

        Assert.Equal("db.example.com", builder.Host);
        Assert.Equal(injection, builder.Password);
        Assert.Equal(injection, builder.Username);
        Assert.Equal(injection, builder.Database);
        Assert.False(builder.Pooling);
        Assert.Equal(SslMode.VerifyFull, builder.SslMode);
    }

    [Fact]
    public void ToString_HidesThePasswordAndTheRows()
    {
        Assert.DoesNotContain("fake-password", Settings().ToString());
        Assert.DoesNotContain("value", new PostgreSqlBatch("sql", ["c"], [["value"]]).ToString());
    }

    // Parsed again, so the test sees what Npgsql reads from the string.
    private static NpgsqlConnectionStringBuilder Build(PostgreSqlServerSettings settings) =>
        new(NpgsqlSessionFactory.BuildConnectionString(settings));

    private static PostgreSqlServerSettings Settings() => new()
    {
        Host = "db.example.com",
        Database = "crm",
        Username = "writer",
        Password = "fake-password",
        TlsMode = PostgreSqlTlsMode.Disable
    };
}
