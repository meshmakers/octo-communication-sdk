using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.PostgreSqlNodes;

/// <summary>
/// Error of <c>PostgreSqlWrite@1</c>. The message holds no credential and is built without row values; the limits of
/// the filter for constraint names are in docs/postgresql-write.md. There is deliberately no inner exception: the text
/// of a database or serializer error can quote values, and inner exceptions reach the execution log.
/// </summary>
public sealed class PostgreSqlWriteException : PipelineExecutionException
{
    /// <summary>
    /// Creates a new instance
    /// </summary>
    /// <param name="message">Message without row values and credentials</param>
    public PostgreSqlWriteException(string message) : base(message)
    {
    }
}
