using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

public class ReopeningLiteDatabaseTests
{
    [Fact]
    public void LiteDb_StillHasTheFieldsThatReachItsOpenTransactions()
    {
        using var database = new LiteDatabase("Filename=:memory:");
        database.BeginTrans();

        Assert.True(LiteDbOpenTransactions.TrySuppressFinalizers(database),
            "LiteDB changed: LiteDatabase._engine, LiteEngine._monitor, TransactionMonitor._slot or .Transactions is gone. " +
            "Adapt or remove LiteDbOpenTransactions; without it a full disk costs memory and a file handle per write.");
    }

    [Fact]
    public void FinalizersNotSwitchedOff_ReopensAtMostOncePerMinute_AndWarnsOnce()
    {
        var time = new FakeTimeProvider();
        var logger = new WarningCounter();
        var opened = 0;
        using var database = new ReopeningLiteDatabase(() =>
        {
            opened++;
            return new LiteDatabase("Filename=:memory:");
        }, logger, _ => false, time);

        for (var failure = 1; failure <= 2; failure++)
        {
            Assert.Throws<IOException>(() => database.Execute<int>(_ => throw new IOException("full")));
            Assert.Throws<IOException>(() => database.Execute(_ => 1));
            Assert.Equal(failure, opened);
            time.Advance(ReopeningLiteDatabase.ReopenDelay);
        }

        Assert.Equal(1, database.Execute(_ => 1));
        Assert.Equal(3, opened);
        Assert.Equal(1, logger.Warnings);
    }

    [Fact]
    public void FailureThatRollsBack_KeepsTheDatabaseOpen()
    {
        var opened = 0;
        using var database = new ReopeningLiteDatabase(() =>
        {
            opened++;
            return new LiteDatabase("Filename=:memory:");
        });

        Assert.Throws<ArgumentException>(() =>
            database.ExecuteInTransaction<int>(_ => throw new ArgumentException("not the storage")));

        Assert.Equal(1, database.ExecuteInTransaction(_ => 1));
        Assert.Equal(1, opened);
    }

    private sealed class WarningCounter : ILogger
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings++;
            }
        }
    }
}
