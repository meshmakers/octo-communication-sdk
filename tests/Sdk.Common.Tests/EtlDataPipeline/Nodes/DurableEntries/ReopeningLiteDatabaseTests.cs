using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

[Collection(FullDiskCollection.Name)]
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
    public void FinalizersNotSwitchedOff_ReopensAtMostOncePerMinute_AndSaysSoOnce()
    {
        var time = new FakeTimeProvider();
        var logger = new WarningLog();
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
        Assert.Single(logger.Warnings, warning => warning.StartsWith("The finalizers"));
    }

    [Fact]
    public void GivenUpDatabase_IsLogged_EachTime()
    {
        var logger = new WarningLog();
        using var database = new ReopeningLiteDatabase(() => new LiteDatabase("Filename=:memory:"), logger);

        for (var failure = 1; failure <= 2; failure++)
        {
            Assert.Throws<IOException>(() => database.Execute<int>(_ => throw new IOException("disk full")));
            Assert.Equal(failure, logger.Warnings.Count);
            Assert.Contains("given up", logger.Warnings[^1]);
            Assert.Contains("disk full", logger.Warnings[^1]);
        }
    }

    [Fact]
    public void CheckpointFailsOnAFullDisk_ReopenReadsTheLargeLogFile()
    {
        const int entries = 300;
        var folder = Directory.CreateTempSubdirectory("litedb-large-log-");
        try
        {
            using var data = new LimitedFile(Path.Combine(folder.FullName, "data.db"));
            using var log = new LimitedFile(Path.Combine(folder.FullName, "data-log.db"));
            var opened = 0;
            using var database = new ReopeningLiteDatabase(() =>
            {
                opened++;
                return new LiteDatabase(data, null, log);
            });
            database.Open();

            data.IsFull = true;
            Assert.ThrowsAny<Exception>(() => database.ExecuteInTransaction(
                d => d.GetCollection("c").Insert(Enumerable.Range(0, entries).Select(i =>
                    new BsonDocument { ["_id"] = i, ["text"] = new string('x', 100_000) })), true));
            Assert.True(log.Length > entries * 100_000L, $"the log holds the whole commit, {log.Length} bytes");
            data.IsFull = false;

            Assert.Equal(entries, database.Execute(d => d.GetCollection("c").Count()));
            Assert.Equal(2, opened);
            database.ExecuteInTransaction(d => d.GetCollection("c").Insert(new BsonDocument { ["_id"] = -1 }), true);
            Assert.Equal(entries + 1, database.Execute(d => d.GetCollection("c").Count()));
        }
        finally
        {
            folder.Delete(true);
        }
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

    private sealed class LimitedFile(string path) : FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite)
    {
        public bool IsFull { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ThrowIfFull();
            base.Write(buffer, offset, count);
        }

        public override void SetLength(long value)
        {
            ThrowIfFull();
            base.SetLength(value);
        }

        private void ThrowIfFull()
        {
            if (IsFull)
            {
                throw new IOException("No space left on device");
            }
        }
    }

    private sealed class WarningLog : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
