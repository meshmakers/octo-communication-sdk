using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Buffering;

public class LiteDbFileFactoryTests
{
    [Fact]
    public void Delete_RemovesTheLogFileThatAFullDiskLeftBehind_AndNoOtherDatabase()
    {
        var folder = Directory.CreateTempSubdirectory("litedb-factory-");
        try
        {
            var factory = new LiteDbFileFactory();
            var fileName = Path.Combine(folder.FullName, "chunk.db");
            var other = Path.Combine(folder.FullName, "other.db");
            factory.Create(other, BsonMapper.Global).Dispose();

            // The names LiteDB really uses, read while the database is open.
            string[] files;
            using (var database = factory.Create(fileName, BsonMapper.Global))
            {
                database.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1 });
                files = Directory.GetFiles(folder.FullName, "chunk*");
            }

            Assert.Equal(2, files.Length);
            foreach (var file in files)
            {
                File.AppendAllText(file, "left behind");
            }

            factory.Delete(fileName);

            Assert.Equal([other], Directory.GetFiles(folder.FullName));
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
