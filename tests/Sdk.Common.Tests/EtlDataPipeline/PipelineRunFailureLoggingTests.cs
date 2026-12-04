using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.Tests.EtlDataPipeline;

public class PipelineRunFailureLoggingTests
{
    private static readonly PipelineFailedOnPurposeException FailedOnPurpose =
        new("transformations[1]", "no gap requests sent", null);

    private static readonly InvalidOperationException Crash = new("connection refused");

    [Fact]
    public void IsFailedOnPurpose_TellsAFailNodeFromAnyOtherError()
    {
        Assert.True(FailedOnPurpose.IsFailedOnPurpose());
        Assert.False(Crash.IsFailedOnPurpose());
        Assert.False(new InvalidOperationException("node failed", FailedOnPurpose).IsFailedOnPurpose());
    }

    [Fact]
    public void LoggerRunFailure_Crash_IsLoggedAsErrorWithTheException()
    {
        var logger = A.Fake<ILogger>();

        logger.LogPipelineRunFailure(Crash, "Pipeline {PipelineId} failed", "pipeline-1");

        var logCall = Assert.Single(Fake.GetCalls(logger), call => call.Method.Name == nameof(ILogger.Log));
        Assert.Equal(LogLevel.Error, logCall.Arguments[0]);
        Assert.Same(Crash, logCall.Arguments[3]);
    }

    [Fact]
    public void LoggerRunFailure_FailedOnPurpose_LogsNothing_BecauseTheOrchestratorLoggedTheWarning()
    {
        var logger = A.Fake<ILogger>();

        logger.LogPipelineRunFailure(FailedOnPurpose, "Pipeline {PipelineId} failed", "pipeline-1");

        Assert.DoesNotContain(Fake.GetCalls(logger), call => call.Method.Name == nameof(ILogger.Log));
    }

    [Fact]
    public void NodeContextRunFailure_Crash_IsLoggedAsErrorWithTheException()
    {
        var nodeContext = A.Fake<INodeContext>();

        nodeContext.PipelineRunFailure(Crash, "Pipeline {PipelineId} failed", "pipeline-1");

        A.CallTo(() => nodeContext.Error(Crash, "Pipeline {PipelineId} failed", A<object[]>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public void NodeContextRunFailure_FailedOnPurpose_LogsNothing()
    {
        var nodeContext = A.Fake<INodeContext>();

        nodeContext.PipelineRunFailure(FailedOnPurpose, "Pipeline {PipelineId} failed", "pipeline-1");

        Assert.DoesNotContain(Fake.GetCalls(nodeContext), call => call.Method.Name is nameof(INodeContext.Error)
            or nameof(INodeContext.Warning));
    }
}
