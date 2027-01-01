using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Buffering;

/// <summary>Buffer files below <c>TestData</c> that an earlier version of the edge buffer wrote.</summary>
internal static class OldBufferFiles
{
    public static void CopyTo(string folder, string testDataFolder)
    {
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "TestData", testDataFolder)))
        {
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }

        // The metadata names the folder in which the files were written.
        using var database = new LiteDatabase(Path.Combine(folder, Constants.MetaDataDatabaseName));
        var chunks = database.GetCollection(nameof(ChunkMetadata));
        foreach (var chunk in chunks.FindAll().ToList())
        {
            chunk["FileName"] = Path.Combine(folder, chunk["_id"].AsGuid + Constants.DatabaseExtension);
            chunks.Update(chunk);
        }
    }
}
