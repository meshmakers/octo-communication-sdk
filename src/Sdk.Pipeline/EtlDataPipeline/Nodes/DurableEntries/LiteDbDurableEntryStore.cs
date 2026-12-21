using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     <see cref="IDurableEntryStore" /> on one LiteDB 5 database file per adapter
///     (<see cref="DurableEntryStoreOptions.FilePath" />): an area is a collection, an entry a document
///     <c>{ _id: key, seq: …, value: … }</c>.
/// </summary>
/// <remarks>
///     <para>
///         One shared <see cref="LiteDatabase" /> for the file, opened on first use with <c>Connection=direct</c> and
///         no password (the file is not encrypted). Every write runs under one lock of the store, inside one explicit
///         LiteDB transaction that is committed before the lock is released; nothing awaits between begin and
///         commit, because LiteDB transactions are bound to the thread. All areas are collections of the same file,
///         so <see cref="PutMany" /> covers several areas with one transaction.
///     </para>
///     <para>
///         <b>Every commit is followed by a forced checkpoint</b>, which copies the committed pages from the LiteDB
///         log into the data file before the write returns. A failure of LiteDB or of the file (open, a full disk,
///         size limits, a disposed store) is thrown to the caller, never logged and swallowed. When the checkpoint
///         fails after the commit the caller gets the exception as well, although the entry may already be in the
///         log; a caller that writes again replaces it (upsert), so the retry is safe.
///     </para>
///     <para>
///         <b>Limit of LiteDB 5: a commit is not guaranteed to be flushed to disk.</b> LiteDB 5 does not force the
///         write of a commit to stable storage (<c>LiteDB/Engine/Disk/DiskService.cs</c> at tag <c>v5.0.21</c>,
///         LiteDB issue #2818). The forced checkpoint narrows the window in which a committed entry lives only in the
///         log; it does not turn the write into an fsync. An entry written shortly before a power loss or a crash of
///         the machine may therefore be lost. This limit was read from the LiteDB source and issue, not measured.
///     </para>
///     <para>
///         Area names are compared without regard to case (LiteDB collection names). Keys are compared exactly; a key
///         is an index key of LiteDB and is limited to about 1 KB. The order of <see cref="Read" /> is the field
///         <c>seq</c>, the next number in the area when the key was first written.
///     </para>
/// </remarks>
internal sealed partial class LiteDbDurableEntryStore : IDurableEntryStore, IDisposable
{
    /// <summary>
    ///     Area of the probe entry of <see cref="CheckWritable" />. <see cref="ValidateArea" /> refuses it, so no
    ///     pipeline can write to it.
    /// </summary>
    internal const string ProbeArea = "_durable_store_probe";

    private const string ValueField = "value";
    private const string SequenceField = "seq";

    private readonly Func<LiteDatabase> _open;
    private readonly Lock _writeLock = new();
    private LiteDatabase? _database;
    private bool _disposed;

    public LiteDbDurableEntryStore(IOptions<DurableEntryStoreOptions> options)
    {
        var filePath = options.Value.FilePath;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException(
                $"{DurableEntryStoreOptions.SectionName}:{nameof(DurableEntryStoreOptions.FilePath)} must not be empty.",
                nameof(options));
        }

        _open = () => Open(filePath);
    }

    /// <summary>
    ///     Creates the store on a database the caller opens; for tests that inject failures of the storage.
    /// </summary>
    internal LiteDbDurableEntryStore(Func<LiteDatabase> open)
    {
        _open = open;
    }

    public void Put(string area, string key, JsonNode? value)
    {
        PutMany([new DurableEntry(area, key, value)]);
    }

    public void PutMany(IReadOnlyCollection<DurableEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry, nameof(entries));
            ValidateArea(entry.Area);
            ValidateKey(entry.Key);
        }

        if (entries.Count == 0)
        {
            return;
        }

        Write(database =>
        {
            foreach (var entry in entries)
            {
                Upsert(database, entry.Area, entry.Key, entry.Value);
            }
        });
    }

    public bool TryGet(string area, string key, out JsonNode? value)
    {
        ValidateArea(area);
        ValidateKey(key);
        var document = Database().GetCollection(area).FindById(new BsonValue(key));
        if (document is null)
        {
            value = null;
            return false;
        }

        value = LiteDbBsonConverter.FromBson(document[ValueField]);
        return true;
    }

    public IReadOnlyList<DurableEntry> Read(string area, int maxCount)
    {
        ValidateArea(area);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);

        var collection = Database().GetCollection(area);
        return collection.Query()
            .OrderBy(BsonExpression.Create("$." + SequenceField))
            .Limit(maxCount)
            .ToList()
            .Select(document => new DurableEntry(area, document["_id"].AsString,
                LiteDbBsonConverter.FromBson(document[ValueField])))
            .ToList();
    }

    public bool Confirm(string area, string key)
    {
        ValidateArea(area);
        ValidateKey(key);

        var deleted = false;
        Write(database => deleted = database.GetCollection(area).Delete(new BsonValue(key)));
        return deleted;
    }

    public void CheckWritable()
    {
        Write(database =>
        {
            var collection = database.GetCollection(ProbeArea);
            collection.Upsert(new BsonDocument { ["_id"] = new BsonValue("probe"), [ValueField] = BsonValue.Null });
            collection.Delete(new BsonValue("probe"));
        });
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _database?.Dispose();
            _database = null;
        }
    }

    /// <summary>
    ///     Returns the open database and opens it on first use. The database is kept only once it opened: a failed open
    ///     (the volume not mounted yet, the file still locked by the previous process) is thrown to this caller and
    ///     tried again on the next call, so the store and its readiness recover without a restart.
    /// </summary>
    private LiteDatabase Database()
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _database ??= _open();
        }
    }

    /// <summary>
    ///     Runs <paramref name="write" /> in one transaction, commits it and forces a checkpoint. A failure rolls the
    ///     transaction back and is thrown.
    /// </summary>
    private void Write(Action<LiteDatabase> write)
    {
        lock (_writeLock)
        {
            var database = Database();
            if (!database.BeginTrans())
            {
                throw new InvalidOperationException("A durable entry transaction is already open on this thread.");
            }

            try
            {
                write(database);
                database.Commit();
            }
            catch
            {
                TryRollback(database);
                throw;
            }

            database.Checkpoint();
        }
    }

    private static void TryRollback(LiteDatabase database)
    {
        try
        {
            database.Rollback();
        }
        catch (Exception)
        {
            // The original failure is the one the caller needs; a failed rollback leaves nothing committed either.
        }
    }

    private static void Upsert(LiteDatabase database, string area, string key, JsonNode? value)
    {
        var collection = database.GetCollection(area);
        collection.EnsureIndex(SequenceField);

        var id = new BsonValue(key);
        var existing = collection.FindById(id);
        long sequence;
        if (existing is not null && existing[SequenceField].IsNumber)
        {
            sequence = existing[SequenceField].AsInt64;
        }
        else
        {
            var last = collection.Query()
                .OrderByDescending(BsonExpression.Create("$." + SequenceField))
                .Limit(1)
                .FirstOrDefault();
            sequence = last is not null && last[SequenceField].IsNumber ? last[SequenceField].AsInt64 + 1 : 1;
        }

        collection.Upsert(new BsonDocument
        {
            ["_id"] = id,
            [SequenceField] = new BsonValue(sequence),
            [ValueField] = LiteDbBsonConverter.ToBson(value)
        });
    }

    private static LiteDatabase Open(string filePath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        return new LiteDatabase(new ConnectionString
        {
            Filename = filePath,
            Connection = ConnectionType.Direct
        });
    }

    internal static void ValidateArea(string area)
    {
        if (area is null || !AreaNamePattern().IsMatch(area)
                         || string.Equals(area, ProbeArea, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"The area name '{area}' is invalid: use a letter or underscore, then letters, digits or underscores (at most 60 characters); '{ProbeArea}' is reserved.",
                nameof(area));
        }
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("The key of a durable entry must not be empty or whitespace.", nameof(key));
        }
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,59}$")]
    private static partial Regex AreaNamePattern();
}
