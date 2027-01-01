using LiteDB;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

/// <summary>
///     Creates or deletes a LiteDatabase
/// </summary>
internal interface ILiteDBFactory
{
    LiteDatabase Create(string fileName, BsonMapper mapper);
    void Delete(string fileName);
}

/// <summary>
///     This implementation creates a LiteDatabase file on disk
/// </summary>
internal class LiteDbFileFactory : ILiteDBFactory
{
    public LiteDatabase Create(string fileName, BsonMapper mapper)
    {
        var folderPath = Path.GetDirectoryName(fileName);
        if (folderPath == null)
        {
            throw EdgeDataBufferException.CantOpenDatabaseFile(fileName);
        }

        if (!Directory.Exists(folderPath))
        {
            Directory.CreateDirectory(folderPath);
        }

        return new LiteDatabase("FileName=" + fileName + ";Mode=Exclusive", mapper);
    }

    public void Delete(string fileName)
    {
        try
        {
            File.Delete(fileName);

            // LiteDB leaves its log behind when the database could not be closed properly, as on a full disk.
            File.Delete(LogFileName(fileName));
        }
        catch (Exception)
        {
            throw EdgeDataBufferException.CantDeleteFile(fileName);
        }
    }

    /// <summary>The name LiteDB gives the log of a database file: <c>name-log.ext</c> beside <c>name.ext</c>.</summary>
    private static string LogFileName(string fileName)
    {
        return Path.Combine(Path.GetDirectoryName(fileName) ?? "",
            Path.GetFileNameWithoutExtension(fileName) + "-log" + Path.GetExtension(fileName));
    }
}

/// <summary>
///     Used for testing purposes. Creates a LiteDatabase in memory
/// </summary>
internal class LiteDbInMemoryFactory : ILiteDBFactory
{
    public LiteDatabase Create(string fileName, BsonMapper mapper)
    {
        return new LiteDatabase("Filename=:memory:", mapper);
    }

    public void Delete(string fileName)
    {
        //nothing to do
    }
}