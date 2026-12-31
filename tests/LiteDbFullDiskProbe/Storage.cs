using System.Collections.Concurrent;
using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;
using Microsoft.Extensions.Options;

namespace LiteDbFullDiskProbe;

/// <summary>Where the probe keeps its databases, and how that place runs full.</summary>
internal interface IStorage
{
    ILiteDBFactory Factory { get; }
    LiteDbDurableEntryStore OpenStore();

    /// <summary>Leaves room for <paramref name="freePages" /> pages of 4 KB.</summary>
    void Fill(int freePages = 0);

    void Free();

    /// <summary>Removes every file.</summary>
    void Reset();

    /// <summary>The files that are still open.</summary>
    string[] OpenFiles();
}

/// <summary>A real folder on a small volume of its own; it is filled with a ballast file.</summary>
internal sealed class DiskStorage(string folder) : IStorage
{
    private readonly string _ballast = Path.Combine(folder, "ballast.bin");

    public ILiteDBFactory Factory { get; } = new LiteDbFileFactory();

    public LiteDbDurableEntryStore OpenStore() => new(Options.Create(new DurableEntryStoreOptions
        { FilePath = Path.Combine(folder, "entries.db") }));

    public void Fill(int freePages = 0)
    {
        // Never fill a real drive, whatever folder the caller names.
        if (new DriveInfo(folder).TotalSize > 16 * 1024 * 1024)
        {
            throw new InvalidOperationException($"'{folder}' is not on a small volume of its own.");
        }

        using var file = new FileStream(_ballast, FileMode.Append, FileAccess.Write, FileShare.None, 1);
        try
        {
            while (true)
            {
                file.Write(new byte[4096]);
            }
        }
        catch (IOException)
        {
            // full
        }

        file.SetLength(Math.Max(0, file.Length - freePages * 4096L));
    }

    public void Free() => File.Delete(_ballast);

    public void Reset()
    {
        foreach (var file in Directory.GetFiles(folder))
        {
            File.Delete(file);
        }
    }

    public string[] OpenFiles()
    {
        return Directory.GetFiles(folder).Where(file =>
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }).Select(file => Path.GetFileName(file)).ToArray();
    }
}

/// <summary>Files in memory that refuse every write while the storage is full; runs on every platform.</summary>
internal sealed class MemoryStorage : IStorage, ILiteDBFactory
{
    private readonly ConcurrentDictionary<string, (Stream Data, Stream Log)> _files = new();
    private readonly Lock _lock = new();
    private long _freeBytes = long.MaxValue;

    public ILiteDBFactory Factory => this;

    public LiteDbDurableEntryStore OpenStore() => new(() => Create("entries.db"));

    public void Fill(int freePages = 0) => SetFreeBytes(freePages * 4096L);

    public void Free() => SetFreeBytes(long.MaxValue);

    public void Reset()
    {
        _files.Clear();
        Free();
    }

    public string[] OpenFiles() => [];

    public LiteDatabase Create(string fileName)
    {
        var file = _files.GetOrAdd(fileName, _ => (new FileInMemory(this), new FileInMemory(this)));
        return new LiteDatabase(file.Data, null, file.Log);
    }

    public void Delete(string fileName) => _files.TryRemove(fileName, out _);

    private void SetFreeBytes(long bytes)
    {
        lock (_lock)
        {
            _freeBytes = bytes;
        }
    }

    private void Take(long bytes)
    {
        lock (_lock)
        {
            if (_freeBytes < bytes)
            {
                throw new IOException("No space left on device");
            }

            _freeBytes -= bytes;
        }
    }

    private sealed class FileInMemory(MemoryStorage storage) : MemoryStream
    {
        // The overload for a span ends here as well: MemoryStream sends it through this one in a derived class.
        public override void Write(byte[] buffer, int offset, int count)
        {
            storage.Take(count);
            base.Write(buffer, offset, count);
        }

        public override void SetLength(long value)
        {
            if (value > Length)
            {
                storage.Take(value - Length);
            }

            base.SetLength(value);
        }

        // LiteDB closes its streams with the database; what they hold stays, as it does in a file.
        protected override void Dispose(bool disposing)
        {
        }
    }
}
