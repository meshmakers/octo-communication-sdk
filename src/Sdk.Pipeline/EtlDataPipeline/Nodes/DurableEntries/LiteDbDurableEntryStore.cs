using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     <see cref="IDurableEntryStore" /> on one LiteDB 5 database file per adapter
///     (<see cref="DurableEntryStoreOptions.FilePath" />): an area is a collection, an entry a document
///     <c>{ _id: key, value: … }</c>.
/// </summary>
/// <remarks>
///     <para>
///         One shared <see cref="LiteDatabase" /> for the file, opened on first use with <c>Connection=direct</c> and
///         no password (the file is not encrypted). Every <see cref="Put" /> is a single LiteDB upsert, which LiteDB
///         runs and commits as one transaction of its own; no explicit transaction is opened, so nothing awaits
///         between begin and commit (LiteDB transactions are bound to the thread). A failure of LiteDB or of the file
///         (open, size limits, a disposed store) is thrown to the caller, never logged and swallowed; unlike
///         <c>LiteDatabaseExtensions.WithTransaction</c> of the edge buffer.
///     </para>
///     <para>
///         <b>Limit of LiteDB 5.0.21: a commit is not guaranteed to be flushed to disk.</b> When <see cref="Put" />
///         returns, LiteDB has committed the change to its log, but in 5.0.21 the write of the commit is not forced
///         to stable storage (<c>LiteDB/Engine/Disk/DiskService.cs</c> lines 167-208 at tag <c>v5.0.21</c>, LiteDB
///         issue #2818; fixed only in the 6.0 prereleases). An entry written shortly before a power loss or a crash
///         of the machine may therefore be lost. This limit was read from the LiteDB source and issue, not measured.
///     </para>
///     <para>
///         Area names are compared without regard to case (LiteDB collection names). Keys are compared exactly; a key
///         is an index key of LiteDB and is limited to about 1 KB.
///     </para>
/// </remarks>
internal sealed partial class LiteDbDurableEntryStore : IDurableEntryStore, IDisposable
{
    private const string ValueField = "value";

    private readonly string _filePath;
    private readonly Lazy<LiteDatabase> _database;
    private bool _disposed;

    public LiteDbDurableEntryStore(IOptions<DurableEntryStoreOptions> options)
    {
        _filePath = options.Value.FilePath;
        if (string.IsNullOrWhiteSpace(_filePath))
        {
            throw new ArgumentException(
                $"{DurableEntryStoreOptions.SectionName}:{nameof(DurableEntryStoreOptions.FilePath)} must not be empty.",
                nameof(options));
        }

        _database = new Lazy<LiteDatabase>(Open, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public void Put(string area, string key, JsonNode? value)
    {
        var collection = Collection(area, key);
        var document = new BsonDocument
        {
            ["_id"] = new BsonValue(key),
            [ValueField] = LiteDbBsonConverter.ToBson(value)
        };
        collection.Upsert(document);
    }

    public bool TryGet(string area, string key, out JsonNode? value)
    {
        var document = Collection(area, key).FindById(new BsonValue(key));
        if (document is null)
        {
            value = null;
            return false;
        }

        value = LiteDbBsonConverter.FromBson(document[ValueField]);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_database.IsValueCreated)
        {
            _database.Value.Dispose();
        }
    }

    private ILiteCollection<BsonDocument> Collection(string area, string key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateArea(area);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("The key of a durable entry must not be empty or whitespace.", nameof(key));
        }

        return _database.Value.GetCollection(area);
    }

    private LiteDatabase Open()
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(_filePath));
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        return new LiteDatabase(new ConnectionString
        {
            Filename = _filePath,
            Connection = ConnectionType.Direct
        });
    }

    internal static void ValidateArea(string area)
    {
        if (area is null || !AreaNamePattern().IsMatch(area))
        {
            throw new ArgumentException(
                $"The area name '{area}' is invalid: use a letter or underscore, then letters, digits or underscores (at most 60 characters).",
                nameof(area));
        }
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,59}$")]
    private static partial Regex AreaNamePattern();
}
