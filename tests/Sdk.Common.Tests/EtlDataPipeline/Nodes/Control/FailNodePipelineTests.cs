using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Extracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Loads;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Sdk.Common.Tests.Fixtures;
using Sdk.Common.Tests.TestData;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Control;

public class FailNodePipelineTests
{
    private const string TenantId = "test-tenant";
    private const string FailMessage = "no gap requests sent";

    private readonly IPipelineLogger _pipelineLogger = A.Fake<IPipelineLogger>();
    private readonly ITestCounter _downstreamCounter = A.Fake<ITestCounter>();
    private readonly IServiceProvider _serviceProvider;

    public FailNodePipelineTests()
    {
        var fixture = new DataPipelineFixture();
        fixture.Services.Replace(ServiceDescriptor.Singleton(_pipelineLogger));
        fixture.Services.AddSingleton(_downstreamCounter);
        _serviceProvider = fixture.Services.BuildServiceProvider();
    }

    private static DefaultEtlContext NewEtlContext(RtEntityId? pipelineRtEntityId = null)
    {
        return new DefaultEtlContext(TenantId, OctoObjectId.GenerateNewId(), Guid.NewGuid(),
            pipelineRtEntityId ?? new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()),
            DateTime.UtcNow, null, new GlobalConfiguration(new List<ConfigurationDto>()),
            new Dictionary<string, object?>());
    }

    private Task<object?> ExecuteAsync(NodeDefinitionRoot pipeline)
    {
        var orchestrator = new EtlDataOrchestrator(_serviceProvider,
            _serviceProvider.GetRequiredService<INodeLookupService>());
        return orchestrator.ExecutePipelineAsync(pipeline, NewEtlContext());
    }

    private static NodeDefinitionRoot TopLevelFailPipeline()
    {
        return new NodeDefinitionRoot
        {
            Transformations = new List<NodeConfiguration>
            {
                new FailNodeConfiguration { Message = FailMessage },
                new TestNodeConfiguration { TargetPath = "$.downstream" }
            }
        };
    }

    private static NodeDefinitionRoot FailInsideForEachPipeline(bool continueOnError)
    {
        return new NodeDefinitionRoot
        {
            Transformations = new List<NodeConfiguration>
            {
                new SetJsonNodeConfiguration
                {
                    TargetPath = "$.items",
                    JsonString = "[{\"failed\":false},{\"failed\":true},{\"failed\":false}]"
                },
                new ForEachNodeConfiguration
                {
                    Path = "$",
                    IterationPath = "$.items",
                    TargetPath = "$.results",
                    MaxDegreeOfParallelism = 1,
                    ContinueOnError = continueOnError,
                    ErrorsPath = continueOnError ? "$.errors" : null,
                    Transformations = new List<NodeConfiguration>
                    {
                        new FailNodeConfiguration { Message = FailMessage, ConditionPath = "$.key.failed" }
                    }
                },
                new TestNodeConfiguration { TargetPath = "$.downstream" }
            }
        };
    }

    [Fact]
    public async Task TopLevel_EndsTheRun_DownstreamNodeDoesNotRun()
    {
        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => ExecuteAsync(TopLevelFailPipeline()));

        Assert.Equal(FailMessage, failure.Message);
        A.CallTo(() => _downstreamCounter.GetNext()).MustNotHaveHappened();
    }

    [Fact]
    public async Task TopLevel_LogsOneWarningWithNodePathAndMessage_AndNoError()
    {
        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => ExecuteAsync(TopLevelFailPipeline()));

        Assert.Contains("Fail", failure.NodePath);
        A.CallTo(() => _pipelineLogger.Warning(A<string>._, A<string>._, A<string>._,
                A<object[]>.That.Matches(args => args.Contains(FailMessage) && args.Contains(failure.NodePath))))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _pipelineLogger.Error(A<string>._, A<string>._, A<string>._, A<object[]>._))
            .MustNotHaveHappened();
        A.CallTo(() => _pipelineLogger.Error(A<string>._, A<string>._, A<Exception>._, A<string>._, A<object[]>._))
            .MustNotHaveHappened();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsideForEach_EndsTheWholeRun_AlsoWithContinueOnError(bool continueOnError)
    {
        var failure = await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => ExecuteAsync(FailInsideForEachPipeline(continueOnError)));

        Assert.Equal(FailMessage, failure.Message);
        A.CallTo(() => _downstreamCounter.GetNext()).MustNotHaveHappened();
        A.CallTo(() => _pipelineLogger.Error(A<string>._, A<string>._, A<Exception>._, A<string>._, A<object[]>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task ExecutionRecord_IsFailed_WithTheMessage_AndKeepsOutputDataSetBefore()
    {
        var reporter = A.Fake<IPipelineExecutionReporter>();
        var registryService = A.Fake<IPipelineRegistryService>();
        var contextCreator = A.Fake<IContextCreatorService>();
        var pipelineRtEntityId = new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
        var dataFlowRtId = OctoObjectId.GenerateNewId();
        var pipeline = new NodeDefinitionRoot
        {
            Transformations = new List<NodeConfiguration>
            {
                new SetJsonNodeConfiguration { TargetPath = "$.summary", JsonString = "{\"sent\":0}" },
                new SetPipelineExecutionResultNodeConfiguration { Path = "$.summary" },
                new FailNodeConfiguration { Message = FailMessage, Code = "GAP_SEND_FAILED" },
                new TestNodeConfiguration { TargetPath = "$.downstream" }
            }
        };
        var registration = new PipelineRegistration(TenantId, dataFlowRtId, pipelineRtEntityId, false, pipeline,
            A.Fake<IGlobalConfiguration>(), new Dictionary<string, object?>());
        PipelineRegistration? registeredPipeline = registration;
        A.CallTo(() => registryService.TryGetPipelineRegistration(TenantId, pipelineRtEntityId,
            out registeredPipeline!)).Returns(true);
        A.CallTo(() => contextCreator.CreateEtlContext<IEtlContext>(A<PipelineRegistration>._,
                A<ExecutePipelineOptions>._, A<Guid>._))
            .Returns(Task.FromResult<IEtlContext>(NewEtlContext(pipelineRtEntityId)));

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace));
        services.AddPipelineRunGuard();
        services.AddSingleton(registryService);
        services.AddSingleton(contextCreator);
        services.AddSingleton(reporter);
        services.AddSingleton(_serviceProvider.GetRequiredService<IEtlDataOrchestrator>());
        var triggerContext = new AdapterTriggerContext(services.BuildServiceProvider(), TenantId, dataFlowRtId,
            pipelineRtEntityId, A.Fake<INodeContext>(), A.Fake<IGlobalConfiguration>());

        var executionId = await triggerContext.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow));
        await Assert.ThrowsAsync<PipelineFailedOnPurposeException>(
            () => triggerContext.EndExecutePipelineAsync(executionId));

        A.CallTo(() => reporter.ReportExecutionEndAsync(executionId, PipelineExecutionStatus.Failed, A<DateTime>._,
                A<int>._, "GAP_SEND_FAILED: " + FailMessage, "{\"sent\":0}", PipelineExecutionFailureKind.Failed))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _downstreamCounter.GetNext()).MustNotHaveHappened();
    }
}
