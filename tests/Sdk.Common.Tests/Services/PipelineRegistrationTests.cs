using Bogus;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Sdk.Common.Tests.Services;

public class PipelineRegistrationTests
{
    private readonly Faker _faker = new();
    private readonly FakeTimeProvider _clock = new();

    private PipelineRegistration CreateTestPipelineRegistration(NodeDefinitionRoot? nodeDefinitionRoot = null)
    {
        return new PipelineRegistration(
            TenantId: _faker.Random.Guid().ToString(),
            DataFlowRtId: OctoObjectId.GenerateNewId(),
            PipelineRtEntityId: new RtEntityId("TestModel/TestType", OctoObjectId.GenerateNewId()),
            IsDebuggingEnabled: _faker.Random.Bool(),
            NodeDefinitionRoot: nodeDefinitionRoot ?? new NodeDefinitionRoot(),
            GlobalConfiguration: A.Fake<IGlobalConfiguration>(),
            Dictionary: new Dictionary<string, object?>()
        ) { TimeProvider = _clock };
    }

    [Fact]
    public void Constructor_ValidParameters_SetsProperties()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var dataFlowRtId = OctoObjectId.GenerateNewId();
        var pipelineRtEntityId = new RtEntityId("TestModel/TestType", OctoObjectId.GenerateNewId());
        var isDebuggingEnabled = true;
        var nodeDefinitionRoot = new NodeDefinitionRoot();
        var globalConfiguration = A.Fake<IGlobalConfiguration>();
        var dictionary = new Dictionary<string, object?>();

        // Act
        var pipelineRegistration = new PipelineRegistration(
            tenantId,
            dataFlowRtId,
            pipelineRtEntityId,
            isDebuggingEnabled,
            nodeDefinitionRoot,
            globalConfiguration,
            dictionary);

        // Assert
        Assert.Equal(tenantId, pipelineRegistration.TenantId);
        Assert.Equal(dataFlowRtId, pipelineRegistration.DataFlowRtId);
        Assert.Equal(pipelineRtEntityId, pipelineRegistration.PipelineRtEntityId);
        Assert.Equal(isDebuggingEnabled, pipelineRegistration.IsDebuggingEnabled);
        Assert.Equal(nodeDefinitionRoot, pipelineRegistration.NodeDefinitionRoot);
        Assert.Equal(globalConfiguration, pipelineRegistration.GlobalConfiguration);
        Assert.Equal(dictionary, pipelineRegistration.Dictionary);
    }

    [Fact]
    public void RegisterExecution_ValidParameters_ReturnsExecution()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();
        var startedDateTime = DateTime.UtcNow;
        var task = Task.FromResult<object?>("result");

        // Act
        var result = pipelineRegistration.RegisterExecution(executionId, startedDateTime, task);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(executionId, result.PipelineExecutionId);
        Assert.Equal(startedDateTime, result.StartedDateTime);
        Assert.Equal(task, result.ExecutePipelineTask);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(20)]
    [InlineData(1000)]
    public async Task RegisterExecution_ManyEndedRuns_EachIsKeptUntilItsEndIsFetched(int count)
    {
        var pipelineRegistration = CreateTestPipelineRegistration();
        var runs = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
        for (var i = 0; i < count; i++)
        {
            pipelineRegistration.RegisterExecution(runs[i], DateTime.UtcNow.AddMinutes(-i), Task.FromResult<object?>(i));
        }

        for (var i = 0; i < count; i++)
        {
            Assert.Equal(i, await pipelineRegistration.UnregisterExecutionAsync(runs[i]));
        }

        Assert.Equal(0, CountKept(pipelineRegistration, runs));
    }

    [Fact]
    public async Task UnregisterExecutionAsync_FailedRun_IsRemoved()
    {
        var pipelineRegistration = CreateTestPipelineRegistration();
        var run = Guid.NewGuid();
        pipelineRegistration.RegisterExecution(run, DateTime.UtcNow,
            Task.FromException<object?>(new InvalidOperationException("broken")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => pipelineRegistration.UnregisterExecutionAsync(run));

        Assert.Equal(0, CountKept(pipelineRegistration, [run]));
    }

    [Fact]
    public void RegisterExecution_EndIsNeverFetched_IsRemovedAfterTheRetentionOnly()
    {
        var pipelineRegistration = CreateTestPipelineRegistration();
        var forgotten = Guid.NewGuid();
        var working = Guid.NewGuid();
        pipelineRegistration.RegisterExecution(forgotten, DateTime.UtcNow, Task.FromResult<object?>("result"));
        pipelineRegistration.RegisterExecution(working, DateTime.UtcNow, new TaskCompletionSource<object?>().Task);

        StartAnother(pipelineRegistration, PipelineRegistration.EndedRunRetention - TimeSpan.FromSeconds(1));
        Assert.Equal(2, CountKept(pipelineRegistration, [forgotten, working]));

        StartAnother(pipelineRegistration, PipelineRegistration.EndedRunCleanupInterval);
        Assert.Equal(0, CountKept(pipelineRegistration, [forgotten]));
        Assert.Equal(1, CountKept(pipelineRegistration, [working]));
    }

    /// <summary>
    ///     The time counts from the end of a run, not from its start.
    /// </summary>
    [Fact]
    public async Task RegisterExecution_LongRunHasJustEnded_IsKept()
    {
        var pipelineRegistration = CreateTestPipelineRegistration();
        var end = new TaskCompletionSource<object?>();
        var run = Guid.NewGuid();
        pipelineRegistration.RegisterExecution(run, DateTime.UtcNow, end.Task);
        for (var i = 0; i < 20; i++)
        {
            StartAnother(pipelineRegistration, PipelineRegistration.EndedRunCleanupInterval);
        }

        end.SetResult("result");
        StartAnother(pipelineRegistration, PipelineRegistration.EndedRunRetention);

        Assert.Equal("result", await pipelineRegistration.UnregisterExecutionAsync(run));
    }

    [Fact]
    public void RegisterExecution_ManyRunsNeverFetched_KeepsThoseOfTheLastMinutesOnly()
    {
        const int perSecond = 2;
        var pipelineRegistration = CreateTestPipelineRegistration();
        var runs = new List<Guid>();
        for (var second = 0; second < 1800; second++)
        {
            for (var i = 0; i < perSecond; i++)
            {
                runs.Add(Guid.NewGuid());
                pipelineRegistration.RegisterExecution(runs[^1], DateTime.UtcNow, Task.FromResult<object?>(null));
            }

            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        // The end of a run is noticed and its age is looked at once per interval each.
        var longest = PipelineRegistration.EndedRunRetention + 2 * PipelineRegistration.EndedRunCleanupInterval;
        Assert.InRange(CountKept(pipelineRegistration, runs),
            PipelineRegistration.EndedRunRetention.TotalSeconds * perSecond, longest.TotalSeconds * perSecond);
    }

    private void StartAnother(PipelineRegistration pipelineRegistration, TimeSpan after)
    {
        _clock.Advance(after);
        pipelineRegistration.RegisterExecution(Guid.NewGuid(), DateTime.UtcNow, Task.FromResult<object?>(null));
    }

    private static int CountKept(PipelineRegistration pipelineRegistration, IEnumerable<Guid> runs)
    {
        return runs.Count(r => pipelineRegistration.GetExecutionStartTime(r) != null);
    }

    [Fact]
    public void GetExecutionPropertyValue_ExistingExecution_ReturnsValue()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();
        var execution = pipelineRegistration.RegisterExecution(executionId, DateTime.UtcNow, Task.FromResult<object?>("result"));
        execution.Properties["testKey"] = "testValue";

        // Act
        var result = pipelineRegistration.GetExecutionPropertyValue<string>(executionId, "testKey");

        // Assert
        Assert.Equal("testValue", result);
    }

    [Fact]
    public void GetExecutionPropertyValue_NonExistingExecution_ReturnsDefault()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();

        // Act
        var result = pipelineRegistration.GetExecutionPropertyValue<string>(Guid.NewGuid(), "testKey");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public void GetExecutionPropertyValue_WrongType_ReturnsDefault()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();
        var execution = pipelineRegistration.RegisterExecution(executionId, DateTime.UtcNow, Task.FromResult<object?>("result"));
        execution.Properties["testKey"] = "stringValue";

        // Act
        var result = pipelineRegistration.GetExecutionPropertyValue<int>(executionId, "testKey");

        // Assert
        Assert.Equal(0, result);
    }

    [Fact]
    public void GetExecutionPropertyValue_NullValue_ReturnsDefault()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();
        var execution = pipelineRegistration.RegisterExecution(executionId, DateTime.UtcNow, Task.FromResult<object?>("result"));
        execution.Properties["testKey"] = null;

        // Act
        var result = pipelineRegistration.GetExecutionPropertyValue<string>(executionId, "testKey");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task UnregisterExecutionAsync_ExistingExecution_ReturnsResult()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();
        var expectedResult = "testResult";
        pipelineRegistration.RegisterExecution(executionId, DateTime.UtcNow, Task.FromResult<object?>(expectedResult));

        // Act
        var result = await pipelineRegistration.UnregisterExecutionAsync(executionId);

        // Assert
        Assert.Equal(expectedResult, result);
        // Verify execution was removed
        var status = pipelineRegistration.GetPipelineExecutionStatus(executionId);
        Assert.Equal(PipelineExecutionStatus.Failed, status);
    }

    [Fact]
    public async Task UnregisterExecutionAsync_NonExistingExecution_ThrowsException()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PipelineExecutionException>(
            () => pipelineRegistration.UnregisterExecutionAsync(executionId));

        Assert.Contains("not found", exception.Message);
    }

    [Fact]
    public void GetPipelineExecutionStatus_CompletedTask_ReturnsCompleted()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();
        pipelineRegistration.RegisterExecution(executionId, DateTime.UtcNow, Task.FromResult<object?>("result"));

        // Act
        var status = pipelineRegistration.GetPipelineExecutionStatus(executionId);

        // Assert
        Assert.Equal(PipelineExecutionStatus.Completed, status);
    }

    [Fact]
    public void GetPipelineExecutionStatus_FaultedTask_ReturnsFailed()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();
        var faultedTask = Task.FromException<object?>(new Exception("Test exception"));
        pipelineRegistration.RegisterExecution(executionId, DateTime.UtcNow, faultedTask);

        // Act
        var status = pipelineRegistration.GetPipelineExecutionStatus(executionId);

        // Assert
        Assert.Equal(PipelineExecutionStatus.Failed, status);
    }

    [Fact]
    public void GetPipelineExecutionStatus_RunningTask_ReturnsRunning()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();
        var executionId = Guid.NewGuid();
        var tcs = new TaskCompletionSource<object?>();
        pipelineRegistration.RegisterExecution(executionId, DateTime.UtcNow, tcs.Task);

        // Act
        var status = pipelineRegistration.GetPipelineExecutionStatus(executionId);

        // Assert
        Assert.Equal(PipelineExecutionStatus.Running, status);
        
        // Cleanup
        tcs.SetResult(null);
    }

    [Fact]
    public void GetPipelineExecutionStatus_NonExistingExecution_ReturnsFailed()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration();

        // Act
        var status = pipelineRegistration.GetPipelineExecutionStatus(Guid.NewGuid());

        // Assert
        Assert.Equal(PipelineExecutionStatus.Failed, status);
    }

    [Fact]
    public async Task StartTriggerPipelineNodesAsync_NoTriggers_ThrowsException()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration(new NodeDefinitionRoot());
        var serviceProvider = A.Fake<IServiceProvider>();

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PipelineExecutionException>(
            () => pipelineRegistration.StartTriggerPipelineNodesAsync(serviceProvider));

        Assert.Contains("trigger missing", exception.Message.ToLower());
    }

    [Fact]
    public async Task StartTriggerPipelineNodesAsync_AlreadyRegistered_ThrowsException()
    {
        // Arrange
        var triggerConfig = A.Fake<TriggerNodeConfiguration>();
        var nodeDefinitionRoot = new NodeDefinitionRoot { Triggers = [triggerConfig] };
        var pipelineRegistration = CreateTestPipelineRegistration(nodeDefinitionRoot);
        
        var serviceProvider = A.Fake<IServiceProvider>();
        var contextCreatorService = A.Fake<IContextCreatorService>();
        var nodeLookupService = A.Fake<INodeLookupService>();
        var logger = A.Fake<IPipelineLogger>();
        var triggerNode = A.Fake<ITriggerPipelineNode>();

        A.CallTo(() => serviceProvider.GetService(typeof(IContextCreatorService))).Returns(contextCreatorService);
        A.CallTo(() => serviceProvider.GetService(typeof(INodeLookupService))).Returns(nodeLookupService);
        A.CallTo(() => serviceProvider.GetService(typeof(IPipelineLogger))).Returns(logger);

        string? nodeQualifiedName = "TestNode";
        A.CallTo(() => nodeLookupService.TryGetNodeConfigurationQualifiedName(A<Type>._, out nodeQualifiedName))
            .Returns(true);
        A.CallTo(() => nodeLookupService.TryCreateInstance(serviceProvider, nodeQualifiedName, out triggerNode))
            .Returns(true);

        var triggerContext = A.Fake<ITriggerContext>();
        A.CallTo(() => contextCreatorService.CreateTriggerContext(
                A<string>._, A<OctoObjectId>._, A<RtEntityId>._, A<INodeContext>._, A<IGlobalConfiguration>._))
            .Returns(triggerContext);

        // The First call should succeed
        await pipelineRegistration.StartTriggerPipelineNodesAsync(serviceProvider);

        // Act & Assert - Second call should fail
        var exception = await Assert.ThrowsAsync<PipelineExecutionException>(
            () => pipelineRegistration.StartTriggerPipelineNodesAsync(serviceProvider));

        Assert.Contains("already registered", exception.Message.ToLower());
    }

    [Fact]
    public async Task StopTriggerPipelineNodesAsync_NoTriggers_ThrowsException()
    {
        // Arrange
        var pipelineRegistration = CreateTestPipelineRegistration(new NodeDefinitionRoot());

        // Act & Assert
        var exception = await Assert.ThrowsAsync<PipelineExecutionException>(
            () => pipelineRegistration.StopTriggerPipelineNodesAsync());

        Assert.Contains("trigger missing", exception.Message.ToLower());
    }

    private (IServiceProvider ServiceProvider, INodeLookupService NodeLookup, ITriggerContext TriggerContext)
        SetupTriggerNodeFakes(params ITriggerPipelineNode[] nodes)
    {
        var serviceProvider = A.Fake<IServiceProvider>();
        var contextCreatorService = A.Fake<IContextCreatorService>();
        var nodeLookupService = A.Fake<INodeLookupService>();
        var logger = A.Fake<IPipelineLogger>();

        A.CallTo(() => serviceProvider.GetService(typeof(IContextCreatorService))).Returns(contextCreatorService);
        A.CallTo(() => serviceProvider.GetService(typeof(INodeLookupService))).Returns(nodeLookupService);
        A.CallTo(() => serviceProvider.GetService(typeof(IPipelineLogger))).Returns(logger);

        string? nodeQualifiedName = "TestNode";
        A.CallTo(() => nodeLookupService.TryGetNodeConfigurationQualifiedName(A<Type>._, out nodeQualifiedName))
            .Returns(true);

        // Hand out the nodes one per TryCreateInstance call so multi-trigger pipelines get
        // distinct node instances.
        var callIndex = 0;
        ITriggerPipelineNode? outNode = null;
        A.CallTo(() => nodeLookupService.TryCreateInstance(serviceProvider, nodeQualifiedName, out outNode))
            .ReturnsLazily(_ => true)
            .AssignsOutAndRefParametersLazily(_ => new object?[] { nodes[Math.Min(callIndex++, nodes.Length - 1)] });

        var triggerContext = A.Fake<ITriggerContext>();
        A.CallTo(() => contextCreatorService.CreateTriggerContext(
                A<string>._, A<OctoObjectId>._, A<RtEntityId>._, A<INodeContext>._, A<IGlobalConfiguration>._))
            .Returns(triggerContext);

        return (serviceProvider, nodeLookupService, triggerContext);
    }

    [Fact]
    public async Task StartTriggerPipelineNodesAsync_SecondTriggerFails_StopsAlreadyStartedTriggers()
    {
        // Regression guard (AB#4806): a partially started pipeline must not leak live trigger
        // nodes — their bus endpoints would keep consuming unmanaged and block re-registration
        // with RESOURCE_LOCKED on the exclusive command queues.
        var trigger1Config = A.Fake<TriggerNodeConfiguration>();
        var trigger2Config = A.Fake<TriggerNodeConfiguration>();
        var nodeDefinitionRoot = new NodeDefinitionRoot { Triggers = [trigger1Config, trigger2Config] };
        var pipelineRegistration = CreateTestPipelineRegistration(nodeDefinitionRoot);

        var node1 = A.Fake<ITriggerPipelineNode>();
        var node2 = A.Fake<ITriggerPipelineNode>();
        var (serviceProvider, _, _) = SetupTriggerNodeFakes(node1, node2);

        A.CallTo(() => node2.StartAsync(A<ITriggerContext>._))
            .Throws(new InvalidOperationException("start failed"));

        // Act
        await Assert.ThrowsAsync<PipelineTriggerExecutionException>(
            () => pipelineRegistration.StartTriggerPipelineNodesAsync(serviceProvider));

        // Assert: the already-started node 1 was rolled back, and the failed node 2 was stopped
        // best-effort (it may have partially registered endpoints before throwing).
        A.CallTo(() => node1.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => node2.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task StartTriggerPipelineNodesAsync_RollbackStopThrows_StillThrowsOriginalError()
    {
        // A failing rollback stop must never mask the original start failure.
        var trigger1Config = A.Fake<TriggerNodeConfiguration>();
        var trigger2Config = A.Fake<TriggerNodeConfiguration>();
        var nodeDefinitionRoot = new NodeDefinitionRoot { Triggers = [trigger1Config, trigger2Config] };
        var pipelineRegistration = CreateTestPipelineRegistration(nodeDefinitionRoot);

        var node1 = A.Fake<ITriggerPipelineNode>();
        var node2 = A.Fake<ITriggerPipelineNode>();
        var (serviceProvider, _, _) = SetupTriggerNodeFakes(node1, node2);

        A.CallTo(() => node1.StopAsync(A<ITriggerContext>._))
            .Throws(new InvalidOperationException("stop failed"));
        A.CallTo(() => node2.StartAsync(A<ITriggerContext>._))
            .Throws(new InvalidOperationException("start failed"));

        var exception = await Assert.ThrowsAsync<PipelineTriggerExecutionException>(
            () => pipelineRegistration.StartTriggerPipelineNodesAsync(serviceProvider));

        Assert.Contains("TestNode", exception.Message);
        A.CallTo(() => node1.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task StopTriggerPipelineNodesAsync_OneStopFails_StillStopsRemainingNodes()
    {
        // Regression guard (AB#4806): aborting the stop loop on the first failing trigger left
        // the remaining trigger nodes running unmanaged (leaked bus consumers -> RESOURCE_LOCKED
        // on re-registration). Every node must be attempted; failures are rethrown afterwards.
        var trigger1Config = A.Fake<TriggerNodeConfiguration>();
        var trigger2Config = A.Fake<TriggerNodeConfiguration>();
        var nodeDefinitionRoot = new NodeDefinitionRoot { Triggers = [trigger1Config, trigger2Config] };
        var pipelineRegistration = CreateTestPipelineRegistration(nodeDefinitionRoot);

        var node1 = A.Fake<ITriggerPipelineNode>();
        var node2 = A.Fake<ITriggerPipelineNode>();
        var (serviceProvider, _, _) = SetupTriggerNodeFakes(node1, node2);

        await pipelineRegistration.StartTriggerPipelineNodesAsync(serviceProvider);

        A.CallTo(() => node1.StopAsync(A<ITriggerContext>._))
            .Throws(new InvalidOperationException("stop failed"));
        A.CallTo(() => node2.StopAsync(A<ITriggerContext>._))
            .Throws(new InvalidOperationException("stop failed"));

        // Act: both stops fail -> aggregated failure, but BOTH nodes must have been attempted
        var exception = await Record.ExceptionAsync(() => pipelineRegistration.StopTriggerPipelineNodesAsync());

        Assert.IsType<AggregateException>(exception);
        A.CallTo(() => node1.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => node2.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task StopTriggerPipelineNodesAsync_SingleStopFails_ThrowsUnregisterTriggerFailed()
    {
        var triggerConfig = A.Fake<TriggerNodeConfiguration>();
        var nodeDefinitionRoot = new NodeDefinitionRoot { Triggers = [triggerConfig] };
        var pipelineRegistration = CreateTestPipelineRegistration(nodeDefinitionRoot);

        var node = A.Fake<ITriggerPipelineNode>();
        var (serviceProvider, _, _) = SetupTriggerNodeFakes(node);

        await pipelineRegistration.StartTriggerPipelineNodesAsync(serviceProvider);

        A.CallTo(() => node.StopAsync(A<ITriggerContext>._))
            .Throws(new InvalidOperationException("stop failed"));

        var exception = await Record.ExceptionAsync(() => pipelineRegistration.StopTriggerPipelineNodesAsync());

        // PipelineUnregisterTriggerFailed returns the base exception type (pre-existing factory quirk)
        Assert.IsType<PipelineExecutionException>(exception);
        Assert.Contains("unregistration failed", exception!.Message);
    }
}
