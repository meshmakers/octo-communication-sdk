using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using LiteDB;
using LiteDB.Engine;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

/// <summary>
///     Takes the open transactions of a LiteDB database that is given up out of the way: their finalizers never run,
///     and no thread keeps them.
/// </summary>
/// <remarks>
///     After an I/O error in a commit, LiteDB 5 can no longer dispose the transaction: the dispose throws "discarded
///     page must be writable", and so does the finalizer, which ends the process (LiteDB issue #2828, fixed only in
///     the 6.0 prereleases). LiteDB also keeps the transaction in a <see cref="ThreadLocal{T}" />, which holds the
///     whole database with its cache and a file handle as long as the thread lives. LiteDB has no public way to reach
///     either, so this class reads three private fields. It can go, together with its tests, when the repository
///     moves to LiteDB 6. Every LiteDB reference of the repository uses the one version of
///     <c>Directory.Build.props</c>, so the fields change only with that line.
/// </remarks>
internal static class LiteDbOpenTransactions
{
    private const string EngineField = "_engine";
    private const string MonitorField = "_monitor";
    private const string SlotField = "_slot";
    private const string TransactionsProperty = "Transactions";
    private const string MonitorType = "LiteDB.Engine.TransactionMonitor";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    ///     Switches off the finalizers of the open transactions. Returns <c>false</c> and changes nothing when LiteDB
    ///     does not look as expected; the database must then stay referenced.
    /// </summary>
    [DynamicDependency(EngineField, typeof(LiteDatabase))]
    [DynamicDependency(MonitorField, typeof(LiteEngine))]
    [DynamicDependency(SlotField, MonitorType, "LiteDB")]
    [DynamicDependency(TransactionsProperty, MonitorType, "LiteDB")]
    public static bool TrySuppressFinalizers(LiteDatabase database)
    {
        if (Monitor(database) is not { } monitor || ThreadSlot(monitor) is null ||
            monitor.GetType().GetProperty(TransactionsProperty)?.GetValue(monitor) is not IEnumerable transactions)
        {
            return false;
        }

        foreach (var transaction in transactions)
        {
            GC.SuppressFinalize(transaction);
        }

        return true;
    }

    /// <summary>
    ///     Takes the transactions out of the threads that opened them. Only for a disposed database that no thread
    ///     works with any more.
    /// </summary>
    public static void ReleaseThreads(LiteDatabase database)
    {
        if (Monitor(database) is { } monitor)
        {
            ThreadSlot(monitor)?.Dispose();
        }
    }

    private static object? Monitor(LiteDatabase database)
    {
        return typeof(LiteDatabase).GetField(EngineField, Private)?.GetValue(database) is LiteEngine engine
            ? typeof(LiteEngine).GetField(MonitorField, Private)?.GetValue(engine)
            : null;
    }

    private static IDisposable? ThreadSlot(object monitor)
    {
        return monitor.GetType().GetField(SlotField, Private)?.GetValue(monitor) as IDisposable;
    }
}
