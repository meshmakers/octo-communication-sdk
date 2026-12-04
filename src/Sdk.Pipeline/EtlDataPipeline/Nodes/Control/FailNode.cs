using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;

/// <summary>
/// Configuration for the Fail node. Exactly one of <see cref="Message" /> and <see cref="MessagePath" /> is set;
/// the pipeline schema rejects both, neither and unknown properties at deploy time.
/// </summary>
[NodeName("Fail", 1)]
[NodeRequiresExactlyOneOf(nameof(Message), nameof(MessagePath))]
[NodeSchemaStrict]
public record FailNodeConfiguration : NodeConfiguration
{
    /// <summary>
    /// The message the failed execution reports.
    /// </summary>
    [PropertyGroup("General", 1)]
    public string? Message { get; set; }

    /// <summary>
    /// Path of the message in the data context. A string is used as it is, any other value as JSON.
    /// </summary>
    [PropertyGroup("Paths", 0, "jsonpath")]
    public string? MessagePath { get; set; }

    /// <summary>
    /// Optional code. The error message of the failed execution is then "&lt;code&gt;: &lt;message&gt;".
    /// </summary>
    [PropertyGroup("General", 2)]
    public string? Code { get; set; }

    /// <summary>
    /// Optional path of a boolean condition. The node fails the execution only when the value is true;
    /// false, null or a missing value continue with the next node. Any other value is an error.
    /// </summary>
    [PropertyGroup("Paths", 1, "jsonpath")]
    public string? ConditionPath { get; set; }
}

/// <summary>
/// Ends the whole pipeline execution as failed with a message, also inside ForEach@1 with ContinueOnError.
/// </summary>
[NodeConfiguration(typeof(FailNodeConfiguration))]
public class FailNode(NodeDelegate next) : IPipelineNode
{
    private static readonly JsonSerializerOptions UnescapedJsonOptions =
        new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var configuration = nodeContext.GetNodeConfiguration<FailNodeConfiguration>();

        var hasMessage = !string.IsNullOrWhiteSpace(configuration.Message);
        var hasMessagePath = !string.IsNullOrWhiteSpace(configuration.MessagePath);
        if (hasMessage == hasMessagePath)
        {
            throw PipelineExecutionException.ConfigurationPropertiesExactlyOneRequired(nodeContext.NodePath,
                nameof(configuration.Message), nameof(configuration.MessagePath));
        }

        var hasCondition = !string.IsNullOrWhiteSpace(configuration.ConditionPath);
        if (hasCondition && !IsConditionMet(dataContext, nodeContext, configuration.ConditionPath!))
        {
            await next(dataContext, nodeContext);
            return;
        }

        var message = hasMessage
            ? configuration.Message!
            : ReadMessage(dataContext, nodeContext, configuration.MessagePath!);
        var redactedMessage = nodeContext.SecretRegistry?.Redact(message) ?? message;
        var redactedCode = nodeContext.SecretRegistry?.Redact(configuration.Code) ?? configuration.Code;

        throw new PipelineFailedOnPurposeException(nodeContext.NodePath.ToString(), redactedMessage, redactedCode);
    }

    private static bool IsConditionMet(IDataContext dataContext, INodeContext nodeContext, string conditionPath)
    {
        var conditionValue = dataContext.Get<JsonNode>(conditionPath);
        if (conditionValue is null)
        {
            return false;
        }

        var valueKind = conditionValue.GetValueKind();
        return valueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => false,
            _ => throw PipelineExecutionException.ConditionNotBoolean(nodeContext.NodePath, conditionPath,
                valueKind.ToString())
        };
    }

    private static string ReadMessage(IDataContext dataContext, INodeContext nodeContext, string messagePath)
    {
        var rawMessageValue = dataContext.Get<JsonNode>(messagePath);
        if (rawMessageValue is null)
        {
            return $"No message found at path '{messagePath}'";
        }

        var messageValue = nodeContext.SecretRegistry?.Redact(rawMessageValue) ?? rawMessageValue;

        return messageValue.GetValueKind() == JsonValueKind.String
            ? messageValue.GetValue<string>()
            : messageValue.ToJsonString(UnescapedJsonOptions);
    }
}
