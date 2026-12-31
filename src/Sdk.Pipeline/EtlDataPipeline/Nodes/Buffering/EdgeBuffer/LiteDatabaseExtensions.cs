using LiteDB;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

internal static class LiteDatabaseExtensions
{
    public static OperationResult<T> WithTransaction<T>(this ReopeningLiteDatabase database, ILogger logger,
        Func<LiteDatabase, T> action)
    {
        try
        {
            return OperationResult<T>.Ok(database.ExecuteInTransaction(action));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error with database action");
            return OperationResult<T>.Error();
        }
    }
}
