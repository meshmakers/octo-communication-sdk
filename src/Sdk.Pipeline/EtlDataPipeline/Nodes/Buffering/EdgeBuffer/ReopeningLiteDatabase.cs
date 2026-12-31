using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using LiteDB;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

/// <summary>
///     A LiteDB database that is given up and opened again after a failed write, so that a full disk does not need a
///     restart of the process.
/// </summary>
/// <remarks>
///     <para>
///         LiteDB 5 cannot go on after an I/O error in a commit: the transaction stays active, blocks every later
///         writer, and can neither be rolled back nor disposed. Its finalizer throws as well, and an exception in a
///         finalizer ends the process. After such an error this class switches off the finalizers of the open
///         transactions (<see cref="LiteDbOpenTransactions" />), disposes the database and opens the file again on
///         the next call. What was committed before is in the file or in its log and is read again; pages of the
///         failed commit are not marked as confirmed in the log and are ignored.
///     </para>
///     <para>
///         Every action runs under one lock, so no thread works with a database while another one gives it up. An
///         action therefore returns materialized results, not a query that still reads from the database. The one
///         exception is <see cref="ChunkedDataBuffer{T}.GetDataPoints" />: a closed chunk takes no more writes and
///         has a single reader, so nothing gives its database up during the read.
///     </para>
///     <para>
///         When the finalizers cannot be switched off, the database stays referenced for the life of the process,
///         so that they never run. That costs memory and a file handle each time, so the file is then opened again
///         at most once per <see cref="ReopenDelay" />; calls in between fail with an <see cref="IOException" />.
///     </para>
///     <para>What LiteDB 5.0.21 can still hold after a failure, and who releases it:</para>
///     <list type="table">
///         <item>
///             <term>Writer of the data and the log file</term>
///             <description>
///                 The dispose. When the open fails, nobody: there is no database, and LiteDB drops the open file.
///             </description>
///         </item>
///         <item>
///             <term>Readers of the failed transaction (data, log)</term>
///             <description>Nobody: the dispose of the transaction fails before it gives them back.</description>
///         </item>
///         <item>
///             <term>Finalizer and thread slot of the transaction</term>
///             <description><see cref="LiteDbOpenTransactions" />.</description>
///         </item>
///         <item>
///             <term>Locks and cache pages</term>
///             <description>Only memory of the old database; the new one has its own.</description>
///         </item>
///     </list>
///     <para>
///         A handle that nobody releases blocks the next open when LiteDB has to cut off an incomplete last page, which
///         a full disk often leaves. <see cref="LeftFileHandles" /> closes such handles. Later ways out: hand LiteDB
///         streams that this code opens and closes itself, or LiteDB 6.
///     </para>
/// </remarks>
internal sealed class ReopeningLiteDatabase(
    Func<LiteDatabase> open,
    ILogger? logger = null,
    Func<LiteDatabase, bool>? trySuppressFinalizers = null,
    TimeProvider? timeProvider = null,
    string? fileName = null,
    LeftFileHandles? leftFileHandles = null) : IDisposable
{
    internal static readonly TimeSpan ReopenDelay = TimeSpan.FromMinutes(1);

    /// <summary>Databases whose transactions must never be finalized; only filled when the finalizers stay on.</summary>
    private static readonly List<LiteDatabase> NeverCollected = [];

    /// <summary><c>LiteException.INVALID_DATAFILE_STATE</c>: LiteDB closes the engine itself on this error.</summary>
    private const int InvalidDatafileState = 999;

    private readonly string _fileName = fileName ?? Guid.NewGuid().ToString();
    private readonly LeftFileHandles _leftFileHandles = leftFileHandles ?? LeftFileHandles.Shared;
    private readonly Lock _lock = new();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private readonly Func<LiteDatabase, bool> _trySuppressFinalizers =
        trySuppressFinalizers ?? LiteDbOpenTransactions.TrySuppressFinalizers;

    private LiteDatabase? _database;
    private bool _isDisposed;
    private DateTimeOffset _reopenNotBefore = DateTimeOffset.MinValue;
    private bool _warned;

    /// <summary>
    ///     Opens the database when it is not open. A failed open is thrown and tried again on the next call.
    /// </summary>
    public void Open()
    {
        lock (_lock)
        {
            Database();
        }
    }

    /// <summary>
    ///     Runs <paramref name="action" /> without an explicit transaction.
    /// </summary>
    public T Execute<T>(Func<LiteDatabase, T> action)
    {
        lock (_lock)
        {
            var database = Database();
            try
            {
                return action(database);
            }
            catch (Exception e) when (IsStorageFailure(e))
            {
                GiveUp(database, e);
                throw;
            }
        }
    }

    /// <summary>
    ///     Runs <paramref name="action" /> in one transaction and commits it, with <paramref name="checkpoint" />
    ///     followed by a forced checkpoint. A failure rolls the transaction back and is thrown.
    /// </summary>
    public T ExecuteInTransaction<T>(Func<LiteDatabase, T> action, bool checkpoint = false)
    {
        return Execute(database =>
        {
            if (!database.BeginTrans())
            {
                throw new InvalidOperationException("A LiteDB transaction is already open on this thread.");
            }

            T result;
            try
            {
                result = action(database);
                database.Commit();
            }
            catch (Exception e)
            {
                // After an I/O error there is nothing to roll back: the caller of this lambda gives the database up.
                if (!IsStorageFailure(e) && !TryRollback(database))
                {
                    GiveUp(database, e);
                }

                throw;
            }

            if (checkpoint)
            {
                database.Checkpoint();
            }

            return result;
        });
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _isDisposed = true;
            _database?.Dispose();
            _database = null;
        }
    }

    private LiteDatabase Database()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_database == null && _timeProvider.GetUtcNow() < _reopenNotBefore)
        {
            throw new IOException($"The database failed and is opened again at {_reopenNotBefore:O} at the earliest.");
        }

        return _database ??= OpenFile();
    }

    private LiteDatabase OpenFile()
    {
        // Known per file, not per instance: when the first open fails, the caller drops this instance.
        _leftFileHandles.ThrowIfWaiting(_fileName);

        var database = TryOpen(out var failure);
        if (database == null && LeftFileHandles.IsInUse(failure) &&
            _leftFileHandles.TryClose(_fileName, out var pause))
        {
            logger?.LogWarning(
                "The database '{FileName}' was still in use after a failure; a garbage collection of {Pause} ms closed " +
                "the file handles that were left, and the file is opened again", _fileName, pause.TotalMilliseconds);
            database = TryOpen(out failure);
        }

        if (database == null)
        {
            _leftFileHandles.Failed(_fileName, LeftFileHandles.IsInUse(failure));
            ExceptionDispatchInfo.Throw(failure!);
        }

        _leftFileHandles.Opened(_fileName);
        return database;
    }

    // A method of its own that has returned before the collection, so that no stack frame keeps what the open left.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private LiteDatabase? TryOpen(out Exception? failure)
    {
        try
        {
            failure = null;
            return open();
        }
        catch (Exception e)
        {
            failure = e;
            return null;
        }
    }

    private static bool IsStorageFailure(Exception e)
    {
        for (var current = e; current != null; current = current.InnerException)
        {
            if (current is IOException or LiteException { ErrorCode: InvalidDatafileState })
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryRollback(LiteDatabase database)
    {
        try
        {
            database.Rollback();
            return true;
        }
        catch (Exception)
        {
            // The original failure is the one the caller needs; a failed rollback leaves nothing committed either.
            return false;
        }
    }

    private void GiveUp(LiteDatabase database, Exception failure)
    {
        _database = null;
        _leftFileHandles.Failed(_fileName, false);

        // Before the dispose, while this method still holds the database: no garbage collection comes in between.
        var isReleased = _trySuppressFinalizers(database);
        if (!isReleased)
        {
            NeverFinalize(database);
        }

        try
        {
            database.Dispose();
        }
        catch (Exception)
        {
            // The database is given up; the failure that led here is the one the caller gets.
        }

        // The lock is held, so no other thread is inside this database, and the next one gets a new database.
        if (isReleased)
        {
            LiteDbOpenTransactions.ReleaseThreads(database);
        }

        GC.KeepAlive(database);

        // Last, because a log on the same full disk can fail as well. Without the stack trace: the caller gets
        // the failure itself, and on a full disk every write comes here.
        logger?.LogWarning(
            "A LiteDB database is given up after a failure and its file is opened again on a later call: {Failure}",
            failure.Message);
    }

    private void NeverFinalize(LiteDatabase database)
    {
        lock (NeverCollected)
        {
            NeverCollected.Add(database);
        }

        _reopenNotBefore = _timeProvider.GetUtcNow() + ReopenDelay;
        if (!_warned)
        {
            _warned = true;
            logger?.LogWarning(
                "The finalizers of a failed LiteDB database could not be switched off (unexpected LiteDB version). " +
                "Each failure now keeps memory and a file handle, and the file is opened again at most once per {Delay}",
                ReopenDelay);
        }
    }
}
