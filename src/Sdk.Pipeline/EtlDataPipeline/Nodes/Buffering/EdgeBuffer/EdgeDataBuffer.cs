using System.Linq.Expressions;
using LiteDB;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

/// <summary>
///     Class responsible for managing the chunks (LiteDatabase files).
/// </summary>
/// <remarks>
///     One buffer serves the whole adapter, but every chunk belongs to exactly one <b>buffer key</b> (AB#11771):
///     the <c>BufferData</c> node of a pipeline writes and reads only the chunks of its own key, so two pipelines
///     never share an open chunk and a flush never sends another pipeline's data. Each key has its own open chunk.
///     <para>
///         A <c>null</c> key addresses the <b>legacy</b> chunks: chunks written by SDK versions before AB#11771
///         carry no key (the metadata field is missing). New code never writes them;
///         <see cref="ClaimLegacyChunks" /> hands them to one key.
///     </para>
/// </remarks>
internal interface IEdgeDataBuffer<T>
{
    /// <summary>
    ///     Returns the open chunk of the key or creates a new one.
    /// </summary>
    IChunkedDataBuffer<T> GetOrCreateOpenChunk(string? bufferKey = null);

    /// <summary>
    ///     Adds a data point to the open chunk of the key (created when missing) under the buffer's lock, so a
    ///     concurrent <see cref="TryCloseCurrentChunk" /> of the same key cannot close the chunk in between.
    /// </summary>
    int AddDataPoint(string? bufferKey, DataPoint<T> dataPoint);

    /// <summary>
    ///     Closes the open chunk of the key and makes it available for reading.
    /// </summary>
    void TryCloseCurrentChunk(string? bufferKey = null, bool dispose = false);

    /// <summary>
    ///     Returns all closed (not deleted) chunks of the key.
    /// </summary>
    IEnumerable<IDisposableChunkedDataBuffer<T>> GetClosedChunks(string? bufferKey = null);

    /// <summary>
    ///     Delete a chunk
    /// </summary>
    void DeleteChunk(IChunkedDataBuffer<T> chunk);

    void MarkAsSent(IChunkedDataBuffer<T> chunk);

    /// <summary>
    ///     Number of not deleted chunks without a buffer key (written before AB#11771).
    /// </summary>
    int CountLegacyChunks();

    /// <summary>
    ///     Assigns every not deleted chunk without a buffer key to <paramref name="bufferKey" />; an open legacy
    ///     chunk is closed. Returns the number of chunks claimed.
    /// </summary>
    int ClaimLegacyChunks(string bufferKey);

    /// <summary>
    ///     Number of not deleted chunks per buffer key, for every chunk that has a key (chunks without a key are
    ///     counted by <see cref="CountLegacyChunks" />).
    /// </summary>
    IReadOnlyDictionary<string, int> CountChunksByKey();
}

/// <summary>
///     Class responsible for managing the chunks (LiteDatabase files)
/// </summary>
internal class EdgeDataBuffer<T> : IEdgeDataBuffer<T>, IDisposable
{
    private const string LegacyKeySlot = "\0legacy";

    private readonly EdgeDataBufferConfiguration _config;
    private readonly ILiteDBFactory _dbFactory;
    private readonly ILogger<EdgeDataBuffer<T>> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ReopeningLiteDatabase _metadataDatabase;
    private readonly Dictionary<string, Tuple<ChunkedDataBuffer<T>, ChunkMetadata>> _currentChunks = new();
    private readonly object _lock = new();
    private bool _isDisposed;

    public EdgeDataBuffer(ILoggerFactory loggerFactory, ILiteDBFactory dbFactory,
        IOptions<EdgeDataBufferConfiguration> configuration)
    {
        _logger = loggerFactory.CreateLogger<EdgeDataBuffer<T>>();
        _loggerFactory = loggerFactory;
        _dbFactory = dbFactory;
        _config = configuration.Value;

        var metaDataPath = Path.Combine(_config.StoragePath, Constants.MetaDataDatabaseName);
        _logger.LogDebug("Creating or opening metadata database: {MetaDataPath}", metaDataPath);
        try
        {
            _metadataDatabase = new ReopeningLiteDatabase(() =>
            {
                var database = dbFactory.Create(metaDataPath, EdgeBufferMapper<T>.Instance);
                database.UtcDate = true;
                return database;
            }, _logger, fileName: metaDataPath);
            _metadataDatabase.Open();
        }
        catch (EdgeDataBufferException e)
        {
            _logger.LogDebug(e, "Error creating metadata database");
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_isDisposed)
            {
                return;
            }

            foreach (var current in _currentChunks.Values)
            {
                UpdateChunkMetadata(current.Item2);
                current.Item1.Dispose();
            }

            _currentChunks.Clear();
            _metadataDatabase.Dispose();
            _isDisposed = true;
        }
    }

    public IChunkedDataBuffer<T> GetOrCreateOpenChunk(string? bufferKey = null)
    {
        lock (_lock)
        {
            EnsureState();
            return GetOrCreateOpenChunkLocked(bufferKey).Item1;
        }
    }

    public int AddDataPoint(string? bufferKey, DataPoint<T> dataPoint)
    {
        lock (_lock)
        {
            EnsureState();
            return GetOrCreateOpenChunkLocked(bufferKey).Item1.AddDataPoint(dataPoint);
        }
    }

    public void TryCloseCurrentChunk(string? bufferKey = null, bool dispose = false)
    {
        lock (_lock)
        {
            EnsureState();

            var slot = SlotOf(bufferKey);
            if (!_currentChunks.TryGetValue(slot, out var current))
            {
                return;
            }

            var chunkMetadata = current.Item2;
            _logger.LogDebug("Closing current chunk: '{ChunkId}' of buffer '{BufferKey}'", chunkMetadata.Id,
                bufferKey);

            chunkMetadata.ClosedAt = DateTimeOffset.UtcNow;
            chunkMetadata.State = ChunkedDataBufferState.Closed;

            try
            {
                UpdateChunkMetadata(chunkMetadata);
            }
            catch
            {
                // The chunk is still the open one of its key: it takes data until a later flush can close it.
                chunkMetadata.ClosedAt = null;
                chunkMetadata.State = ChunkedDataBufferState.Open;
                throw;
            }

            current.Item1.Close();
            if (dispose)
            {
                current.Item1.Dispose();
            }

            _currentChunks.Remove(slot);
        }
    }

    public IEnumerable<IDisposableChunkedDataBuffer<T>> GetClosedChunks(string? bufferKey = null)
    {
        List<ChunkMetadata> chunks;
        lock (_lock)
        {
            EnsureState();

            chunks = FindByKey(bufferKey)
                .Where(x => x.State == ChunkedDataBufferState.Closed && x.DeletedAt == null)
                .OrderBy(x => x.CreatedAt)
                .ToList();
        }

        var logger = _loggerFactory.CreateLogger<ChunkedDataBuffer<T>>();
        foreach (var chunk in chunks)
        {
            var metadata = chunk;
            yield return new ChunkedDataBuffer<T>(logger, metadata, _dbFactory, () => UpdateMetadata(metadata));
        }
    }

    public void DeleteChunk(IChunkedDataBuffer<T> chunk)
    {
        var c = (ChunkedDataBuffer<T>)chunk;

        lock (_lock)
        {
            EnsureState();

            _logger.LogDebug("Deleting chunk: '{ChunkId}'", c.Metadata.Id);

            c.Metadata.DeletedAt = DateTimeOffset.UtcNow;
            UpdateChunkMetadata(c.Metadata);
        }

        c.Dispose();

        _dbFactory.Delete(c.Metadata.FileName);
        LeftFileHandles.Shared.Deleted(c.Metadata.FileName);
    }

    public void MarkAsSent(IChunkedDataBuffer<T> chunk)
    {
        var c = (ChunkedDataBuffer<T>)chunk;

        lock (_lock)
        {
            EnsureState();

            _logger.LogDebug("Marking chunk as sent: '{ChunkId}'", c.Metadata.Id);
            c.Metadata.SentAt = DateTimeOffset.UtcNow;
            UpdateChunkMetadata(c.Metadata);
        }
    }

    public int CountLegacyChunks()
    {
        lock (_lock)
        {
            EnsureState();
            return FindByKey(null).Count(x => x.DeletedAt == null);
        }
    }

    public int ClaimLegacyChunks(string bufferKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(bufferKey);

        lock (_lock)
        {
            EnsureState();

            // A legacy chunk that is open in this process (only through the key-less API) is closed first, so its
            // file handle is released and its data count persisted.
            if (_currentChunks.TryGetValue(LegacyKeySlot, out var legacyCurrent))
            {
                legacyCurrent.Item1.Close();
                legacyCurrent.Item1.Dispose();
                _currentChunks.Remove(LegacyKeySlot);
            }

            var claimed = 0;
            foreach (var metadata in FindByKey(null).Where(x => x.DeletedAt == null).ToList())
            {
                metadata.BufferKey = bufferKey;
                if (metadata.State == ChunkedDataBufferState.Open)
                {
                    metadata.State = ChunkedDataBufferState.Closed;
                    metadata.ClosedAt = DateTimeOffset.UtcNow;
                }

                UpdateChunkMetadata(metadata);
                claimed++;
            }

            return claimed;
        }
    }

    private Tuple<ChunkedDataBuffer<T>, ChunkMetadata> GetOrCreateOpenChunkLocked(string? bufferKey)
    {
        var slot = SlotOf(bufferKey);
        if (_currentChunks.TryGetValue(slot, out var current))
        {
            return current;
        }

        // An open chunk of the key survives a restart in the metadata database: continue writing into it.
        var chunkMetadata = FindByKey(bufferKey)
            .FirstOrDefault(x => x.State == ChunkedDataBufferState.Open && x.DeletedAt == null);

        current = chunkMetadata == null ? CreateNewChunk(bufferKey) : LoadChunk(chunkMetadata);
        _currentChunks[slot] = current;
        return current;
    }

    public IReadOnlyDictionary<string, int> CountChunksByKey()
    {
        lock (_lock)
        {
            EnsureState();
            return Find(x => x.BufferKey != null && x.DeletedAt == null)
                .GroupBy(x => x.BufferKey!)
                .ToDictionary(g => g.Key, g => g.Count());
        }
    }

    private List<ChunkMetadata> FindByKey(string? bufferKey)
    {
        // Chunks written before AB#11771 have no BufferKey field at all; LiteDB reads the missing field as null.
        return bufferKey == null
            ? Find(x => x.BufferKey == null)
            : Find(x => x.BufferKey == bufferKey);
    }

    private List<ChunkMetadata> Find(Expression<Func<ChunkMetadata, bool>> predicate)
    {
        return _metadataDatabase.Execute(database => Chunks(database).Find(predicate).ToList());
    }

    private void UpdateChunkMetadata(ChunkMetadata metadata)
    {
        _metadataDatabase.Execute(database => Chunks(database).Update(metadata));
    }

    private static ILiteCollection<ChunkMetadata> Chunks(LiteDatabase database)
    {
        return database.GetCollection<ChunkMetadata>();
    }

    private Tuple<ChunkedDataBuffer<T>, ChunkMetadata> LoadChunk(ChunkMetadata chunkMetadata)
    {
        var logger = _loggerFactory.CreateLogger<ChunkedDataBuffer<T>>();
        var chunkedBuffer = new ChunkedDataBuffer<T>(logger, chunkMetadata, _dbFactory,
            () => UpdateMetadata(chunkMetadata));
        return new Tuple<ChunkedDataBuffer<T>, ChunkMetadata>(chunkedBuffer, chunkMetadata);
    }

    private Tuple<ChunkedDataBuffer<T>, ChunkMetadata> CreateNewChunk(string? bufferKey)
    {
        var id = Guid.NewGuid();
        var fileName = Path.ChangeExtension(id.ToString(), Constants.DatabaseExtension);
        var chunkMetadata = new ChunkMetadata
        {
            Id = id,
            FileName = Path.Combine(_config.StoragePath, fileName),
            CreatedAt = DateTimeOffset.UtcNow,
            BufferKey = bufferKey
        };

        _logger.LogDebug("Creating new Chunk: '{ChunkId}' for buffer '{BufferKey}'", chunkMetadata.Id, bufferKey);

        var logger = _loggerFactory.CreateLogger<ChunkedDataBuffer<T>>();

        // The metadata first: when the file cannot be created, the next call finds this chunk and tries its file again
        // instead of leaving one more file behind.
        _metadataDatabase.Execute(database => Chunks(database).Insert(chunkMetadata));
        var chunkedBuffer = new ChunkedDataBuffer<T>(logger, chunkMetadata, _dbFactory,
            () => UpdateMetadata(chunkMetadata));
        return new Tuple<ChunkedDataBuffer<T>, ChunkMetadata>(chunkedBuffer, chunkMetadata);
    }

    private void UpdateMetadata(ChunkMetadata metadata)
    {
        // Called by ChunkedDataBuffer after every insert, synchronously (see its comment). The lock is re-entrant,
        // so AddDataPoint (which already holds it) and a direct write on a chunk both serialize with Close.
        lock (_lock)
        {
            _metadataDatabase.WithTransaction(_logger, database => Chunks(database).Update(metadata));
        }
    }

    private static string SlotOf(string? bufferKey) => bufferKey ?? LegacyKeySlot;

    private void EnsureState()
    {
        if (_metadataDatabase == null)
        {
            throw EdgeDataBufferException.MetadataUninitialized();
        }

        if (_isDisposed)
        {
            throw EdgeDataBufferException.Disposed();
        }
    }
}
