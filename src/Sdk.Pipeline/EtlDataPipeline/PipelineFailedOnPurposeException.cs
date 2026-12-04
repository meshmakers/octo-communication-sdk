namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline;

/// <summary>
/// Ends a pipeline execution as failed on purpose (Fail@1): an expected outcome the pipeline author chose,
/// not a crash. The message is the error message of the failed execution: <c>&lt;code&gt;: &lt;message&gt;</c>
/// when a code is set, otherwise the message alone. Hosts log it as one warning line without a stack trace.
/// </summary>
public sealed class PipelineFailedOnPurposeException : DataPipelineException
{
    /// <summary>
    /// Constructor.
    /// </summary>
    /// <param name="nodePath">Path of the node that ended the execution</param>
    /// <param name="message">The message of the pipeline author, already redacted</param>
    /// <param name="code">Optional code of the pipeline author, already redacted</param>
    internal PipelineFailedOnPurposeException(string nodePath, string message, string? code)
        : base(string.IsNullOrWhiteSpace(code) ? message : $"{code}: {message}")
    {
        NodePath = nodePath;
        AuthorMessage = message;
        Code = string.IsNullOrWhiteSpace(code) ? null : code;
    }

    private string AuthorMessage { get; }

    internal PipelineFailedOnPurposeException Redacted(Func<string?, string?> redact)
    {
        return new PipelineFailedOnPurposeException(NodePath, redact(AuthorMessage) ?? string.Empty, redact(Code));
    }

    /// <summary>
    /// Path of the node that ended the execution.
    /// </summary>
    public string NodePath { get; }

    /// <summary>
    /// The optional code of the pipeline author.
    /// </summary>
    public string? Code { get; }
}
