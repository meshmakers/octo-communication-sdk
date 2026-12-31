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
    void Fill();
    void Free();
}

/// <summary>A real folder on a small volume of its own; it is filled with a ballast file.</summary>
internal sealed class DiskStorage(string folder) : IStorage
{
    private readonly string _ballast = Path.Combine(folder, "ballast.bin");

    public ILiteDBFactory Factory { get; } = new LiteDbFileFactory();

    public LiteDbDurableEntryStore OpenStore() => new(Options.Create(new DurableEntryStoreOptions
        { FilePath = Path.Combine(folder, "entries.db") }));

    public void Fill()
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
    }

    public void Free() => File.Delete(_ballast);
}

/// <summary>Files in memory that refuse every write while the storage is full; runs on every platform.</summary>
internal sealed class MemoryStorage : IStorage, ILiteDBFactory
{
    private readonly Dictionary<string, (Stream Data, Stream Log)> _files = [];
    private bool _isFull;

    public ILiteDBFactory Factory => this;

    public LiteDbDurableEntryStore OpenStore() => new(() => Create("entries.db"));

    public void Fill() => _isFull = true;

    public void Free() => _isFull = false;

    public LiteDatabase Create(string fileName)
    {
        if (!_files.TryGetValue(fileName, out var file))
        {
            _files[fileName] = file = (new FileInMemory(this), new FileInMemory(this));
        }

        return new LiteDatabase(file.Data, null, file.Log);
    }

    public void Delete(string fileName) => _files.Remove(fileName);

    private sealed class FileInMemory(MemoryStorage storage) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            ThrowIfFull();
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ThrowIfFull();
            base.Write(buffer);
        }

        public override void SetLength(long value)
        {
            if (value > Length)
            {
                ThrowIfFull();
            }

            base.SetLength(value);
        }

        // LiteDB closes its streams with the database; what they hold stays, as it does in a file.
        protected override void Dispose(bool disposing)
        {
        }

        private void ThrowIfFull()
        {
            if (storage._isFull)
            {
                throw new IOException("No space left on device");
            }
        }
    }
}
