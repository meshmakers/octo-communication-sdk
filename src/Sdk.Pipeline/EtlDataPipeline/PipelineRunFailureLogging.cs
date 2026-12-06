using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline;

/// <summary>
/// The one rule for logging a failed pipeline run in a host or trigger: a run a Fail@1 node ended on purpose
/// was already logged by the orchestrator as one warning line with node path and message, so the host logs
/// nothing more for it; any other failure is logged as an error with its exception.
/// </summary>
public static class PipelineRunFailureLogging
{
    /// <summary>
    /// True when the exception is a run a Fail@1 node ended on purpose.
    /// </summary>
    /// <param name="exception">The exception of the failed run</param>
    public static bool IsFailedOnPurpose(this Exception exception)
    {
        return exception is PipelineFailedOnPurposeException;
    }

    /// <summary>
    /// Logs a failed run as an error with its exception, unless a Fail@1 node ended it on purpose.
    /// </summary>
    /// <param name="logger">The host's logger</param>
    /// <param name="exception">The exception of the failed run</param>
    /// <param name="message">Message template of the error line</param>
    /// <param name="args">Arguments of the message template</param>
    public static void LogPipelineRunFailure(this ILogger logger, Exception exception, string message,
        params object?[] args)
    {
        if (exception.IsFailedOnPurpose())
        {
            return;
        }

        logger.LogError(exception, message, args);
    }

    /// <summary>
    /// Logs a failed run as an error of the trigger node with its exception, unless a Fail@1 node ended it on
    /// purpose.
    /// </summary>
    /// <param name="nodeContext">The trigger node's context</param>
    /// <param name="exception">The exception of the failed run</param>
    /// <param name="message">Message template of the error line</param>
    /// <param name="args">Arguments of the message template</param>
    public static void PipelineRunFailure(this INodeContext nodeContext, Exception exception, string message,
        params object[] args)
    {
        if (exception.IsFailedOnPurpose())
        {
            return;
        }

        nodeContext.Error(exception, message, args);
    }
}
