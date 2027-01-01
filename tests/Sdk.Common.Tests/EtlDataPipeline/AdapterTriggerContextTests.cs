using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Loads;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.Tests.EtlDataPipeline;

public class AdapterTriggerContextTests
{
    private const string TenantId = "test-tenant";

    private readonly IPipelineRegistryService _pipelineRegistryService;
    private readonly IEtlDataOrchestrator _etlDataOrchestrator;
    private readonly IContextCreatorService _contextCreatorService;
    private readonly IPipelineExecutionReporter _executionReporter;
    private readonly AdapterTriggerContext _sut;
    private readonly RtEntityId _pipelineRtEntityId;
    private readonly PipelineRegistration _pipelineRegistration;

    public AdapterTriggerContextTests()
    {
        _pipelineRegistryService = A.Fake<IPipelineRegistryService>();
        _etlDataOrchestrator = A.Fake<IEtlDataOrchestrator>();
        _contextCreatorService = A.Fake<IContextCreatorService>();
        _executionReporter = A.Fake<IPipelineExecutionReporter>();

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace));
        services.AddPipelineRunGuard();
        services.AddSingleton(_pipelineRegistryService);
        services.AddSingleton(_etlDataOrchestrator);
        services.AddSingleton(_contextCreatorService);
        services.AddSingleton<IPipelineExecutionReporter>(_executionReporter);
        var serviceProvider = services.BuildServiceProvider();

        _pipelineRtEntityId = new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
        var dataFlowRtId = OctoObjectId.GenerateNewId();
        var nodeContext = A.Fake<INodeContext>();
        var globalConfiguration = A.Fake<IGlobalConfiguration>();

        _pipelineRegistration = new PipelineRegistration(
            TenantId,
            dataFlowRtId,
            _pipelineRtEntityId,
            false,
            new NodeDefinitionRoot { Transformations = new List<NodeConfiguration>() },
            globalConfiguration,
            new Dictionary<string, object?>());

        PipelineRegistration? outRegistration = _pipelineRegistration;
        A.CallTo(() => _pipelineRegistryService.TryGetPipelineRegistration(
                TenantId, _pipelineRtEntityId, out outRegistration!))
            .Returns(true);

        _sut = new AdapterTriggerContext(
            serviceProvider, TenantId, dataFlowRtId, _pipelineRtEntityId,
            nodeContext, globalConfiguration);
    }

    [Fact]
    public async Task EndExecutePipelineAsync_ReportsCompletedStatus()
    {
        // Arrange: start a pipeline execution
        var etlContext = A.Fake<IEtlContext>();
        etlContext.PipelineExecutionResult = null; // an unset string of a fake is ""
        A.CallTo(() => etlContext.Properties)
            .Returns(new Dictionary<string, object?>());

        A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                A<PipelineRegistration>._, A<ExecutePipelineOptions>._, A<Guid>._))
            .Returns(Task.FromResult(etlContext));

        A.CallTo(() => _etlDataOrchestrator.ExecutePipelineAsync(
                A<NodeDefinitionRoot>._, A<IEtlContext>._, null, A<object?>._))
            .Returns(Task.FromResult<object?>("result"));

        A.CallTo(() => _executionReporter.ReportExecutionStartAsync(
                A<RtEntityId>._, A<Guid>._, A<PipelineTriggerType>._, A<DateTime>._, A<string?>._))
            .Returns(Task.CompletedTask);

        var executionId = await _sut.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow));

        // Act
        var result = await _sut.EndExecutePipelineAsync(executionId);

        // Assert
        A.CallTo(() => _executionReporter.ReportExecutionEndAsync(
                executionId,
                PipelineExecutionStatus.Completed,
                A<DateTime>._,
                A<int>._,
                null,
                null,
                null))
            .MustHaveHappenedOnceExactly();

        Assert.Equal("result", result);
    }

    [Fact]
    public async Task EndExecutePipelineAsync_WithExecutionResult_ReportsOutputData()
    {
        // Arrange
        var etlContext = A.Fake<IEtlContext>();
        etlContext.PipelineExecutionResult = "{\"data\":\"test\"}";

        A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                A<PipelineRegistration>._, A<ExecutePipelineOptions>._, A<Guid>._))
            .Returns(Task.FromResult(etlContext));

        A.CallTo(() => _etlDataOrchestrator.ExecutePipelineAsync(
                A<NodeDefinitionRoot>._, A<IEtlContext>._, null, A<object?>._))
            .Returns(Task.FromResult<object?>(null));

        A.CallTo(() => _executionReporter.ReportExecutionStartAsync(
                A<RtEntityId>._, A<Guid>._, A<PipelineTriggerType>._, A<DateTime>._, A<string?>._))
            .Returns(Task.CompletedTask);

        var executionId = await _sut.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow));

        // Act
        await _sut.EndExecutePipelineAsync(executionId);

        // Assert: the result of the run's own context is passed to reporter
        A.CallTo(() => _executionReporter.ReportExecutionEndAsync(
                executionId,
                PipelineExecutionStatus.Completed,
                A<DateTime>._,
                A<int>._,
                null,
                "{\"data\":\"test\"}",
                null))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ReportStatusAsync_ForwardsTheLineToTheReporter()
    {
        // AB#5385: the trigger context is the node's only handle; the line reaches the controller
        // through the same reporter that carries the execution start/end reports.
        await _sut.ReportStatusAsync("2026-09-26T17:40:12Z · seen 12, imported 12",
            cancellationToken: TestContext.Current.CancellationToken);

        A.CallTo(() => _executionReporter.ReportPipelineStatusAsync(
                _pipelineRtEntityId, "2026-09-26T17:40:12Z · seen 12, imported 12", false, A<DateTime>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ReportStatusAsync_ErrorFlagIsForwarded()
    {
        await _sut.ReportStatusAsync("ERROR folder not found", isError: true,
            cancellationToken: TestContext.Current.CancellationToken);

        A.CallTo(() => _executionReporter.ReportPipelineStatusAsync(
                _pipelineRtEntityId, "ERROR folder not found", true, A<DateTime>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task ReportStatusAsync_ReporterThrows_DoesNotPropagate()
    {
        // A status line must never take a poll loop down.
        A.CallTo(() => _executionReporter.ReportPipelineStatusAsync(
                A<RtEntityId>._, A<string>._, A<bool>._, A<DateTime>._))
            .ThrowsAsync(new InvalidOperationException("hub gone"));

        await _sut.ReportStatusAsync("line", cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReportStatusAsync_WithoutReporter_IsANoOp()
    {
        // A host that registered no IPipelineExecutionReporter drops the line silently, exactly
        // like it drops the execution reports.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPipelineRunGuard();
        services.AddSingleton(_pipelineRegistryService);
        services.AddSingleton(_etlDataOrchestrator);
        services.AddSingleton(_contextCreatorService);
        var sut = new AdapterTriggerContext(services.BuildServiceProvider(), TenantId,
            OctoObjectId.GenerateNewId(), _pipelineRtEntityId, A.Fake<INodeContext>(), A.Fake<IGlobalConfiguration>());

        await sut.ReportStatusAsync("line", cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task EndExecutePipelineAsync_WhenPipelineFails_ReportsFailedStatus()
    {
        // Arrange
        var etlContext = A.Fake<IEtlContext>();
        etlContext.PipelineExecutionResult = null; // an unset string of a fake is ""
        A.CallTo(() => etlContext.Properties)
            .Returns(new Dictionary<string, object?>());

        A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                A<PipelineRegistration>._, A<ExecutePipelineOptions>._, A<Guid>._))
            .Returns(Task.FromResult(etlContext));

        A.CallTo(() => _etlDataOrchestrator.ExecutePipelineAsync(
                A<NodeDefinitionRoot>._, A<IEtlContext>._, null, A<object?>._))
            .ThrowsAsync(new InvalidOperationException("Pipeline failed"));

        A.CallTo(() => _executionReporter.ReportExecutionStartAsync(
                A<RtEntityId>._, A<Guid>._, A<PipelineTriggerType>._, A<DateTime>._, A<string?>._))
            .Returns(Task.CompletedTask);

        var executionId = await _sut.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow));

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _sut.EndExecutePipelineAsync(executionId));

        // The reporter should still be called with Failed status
        A.CallTo(() => _executionReporter.ReportExecutionEndAsync(
                executionId,
                PipelineExecutionStatus.Failed,
                A<DateTime>._,
                A<int>._,
                "Pipeline failed",
                null,
                PipelineExecutionFailureKind.Failed))
            .MustHaveHappenedOnceExactly();

        // AB#5493 moved the start report ahead of context creation; a run that fails in the
        // pipeline itself must still produce exactly one start and one end.
        A.CallTo(() => _executionReporter.ReportExecutionStartAsync(
                _pipelineRtEntityId, executionId, A<PipelineTriggerType>._, A<DateTime>._, A<string?>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task EndExecutePipelineAsync_WhenAWriteIsNotAcknowledged_ReportsOutcomeUnknown()
    {
        // AB#8037: a write the database did not acknowledge may be on the primary; the controller must learn that as a
        // structured kind so a pipeline method answers METHOD_OUTCOME_UNKNOWN, not METHOD_HANDLER_FAILED
        var etlContext = A.Fake<IEtlContext>();
        etlContext.PipelineExecutionResult = null; // an unset string of a fake is ""
        A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
        A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                A<PipelineRegistration>._, A<ExecutePipelineOptions>._, A<Guid>._))
            .Returns(Task.FromResult(etlContext));
        A.CallTo(() => _etlDataOrchestrator.ExecutePipelineAsync(
                A<NodeDefinitionRoot>._, A<IEtlContext>._, null, A<object?>._))
            .ThrowsAsync(new InvalidOperationException("Database operation 'ApplyChangesAsync' failed.",
                new MongoDB.Driver.FakeWriteConcernFaultException()));

        var executionId = await _sut.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.EndExecutePipelineAsync(executionId));

        A.CallTo(() => _executionReporter.ReportExecutionEndAsync(
                executionId,
                PipelineExecutionStatus.Failed,
                A<DateTime>._,
                A<int>._,
                "Database operation 'ApplyChangesAsync' failed.",
                null,
                PipelineExecutionFailureKind.OutcomeUnknown))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task StartExecutePipelineAsync_WhenContextCreationFailsOnAnUnacknowledgedWrite_ReportsOutcomeUnknown()
    {
        // AB#8037: the pre-start failure path classifies like the running pipeline
        A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                A<PipelineRegistration>._, A<ExecutePipelineOptions>._, A<Guid>._))
            .ThrowsAsync(new MongoDB.Driver.FakeWriteConcernFaultException());

        await Assert.ThrowsAsync<MongoDB.Driver.FakeWriteConcernFaultException>(
            () => _sut.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow)));

        A.CallTo(() => _executionReporter.ReportExecutionEndAsync(
                A<Guid>._,
                PipelineExecutionStatus.Failed,
                A<DateTime>._,
                A<int>._,
                A<string?>._,
                A<string?>._,
                PipelineExecutionFailureKind.OutcomeUnknown))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task StartExecutePipelineAsync_WhenContextCreationFails_ReportsStartAndFailedEndThenRethrows()
    {
        // AB#5493: on prod-1 the finAPI trigger failed on every tick for four days inside
        // CreateEtlContext ("System tenant database does not exist") — before the start was
        // reported, so the controller never recorded an execution and the failure metric stayed
        // at zero. The failure must now reach the controller as a Failed execution.
        A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                A<PipelineRegistration>._, A<ExecutePipelineOptions>._, A<Guid>._))
            .ThrowsAsync(new InvalidOperationException("System tenant database does not exist"));

        Guid? startedExecutionId = null;
        A.CallTo(() => _executionReporter.ReportExecutionStartAsync(
                A<RtEntityId>._, A<Guid>._, A<PipelineTriggerType>._, A<DateTime>._, A<string?>._))
            .Invokes((RtEntityId _, Guid id, PipelineTriggerType _, DateTime _, string? _) => startedExecutionId = id)
            .Returns(Task.CompletedTask);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _sut.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow)));
        Assert.Equal("System tenant database does not exist", ex.Message);

        // Start and end are reported exactly once each, under the same execution id, with the
        // exception message as the error.
        Assert.NotNull(startedExecutionId);
        A.CallTo(() => _executionReporter.ReportExecutionStartAsync(
                _pipelineRtEntityId, startedExecutionId!.Value, A<PipelineTriggerType>._, A<DateTime>._, A<string?>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => _executionReporter.ReportExecutionEndAsync(
                startedExecutionId.Value,
                PipelineExecutionStatus.Failed,
                A<DateTime>._,
                A<int>._,
                "System tenant database does not exist",
                null,
                PipelineExecutionFailureKind.Failed))
            .MustHaveHappenedOnceExactly();

        // Nothing ran and nothing dangles: no orchestrator call, no execution left registered.
        A.CallTo(() => _etlDataOrchestrator.ExecutePipelineAsync(
                A<NodeDefinitionRoot>._, A<IEtlContext>._, A<IPipelineDebugger?>._, A<object?>._,
                A<IPipelineExecutionMode?>._))
            .MustNotHaveHappened();
        Assert.Null(_pipelineRegistration.GetExecutionStartTime(startedExecutionId.Value));
    }

    [Fact]
    public async Task StartExecutePipelineAsync_WhenContextCreationFails_WithoutReporter_StillRethrows()
    {
        // A host without a reporter has nowhere to report to; the failure still surfaces to the
        // trigger exactly as before.
        A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                A<PipelineRegistration>._, A<ExecutePipelineOptions>._, A<Guid>._))
            .ThrowsAsync(new InvalidOperationException("System tenant database does not exist"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPipelineRunGuard();
        services.AddSingleton(_pipelineRegistryService);
        services.AddSingleton(_etlDataOrchestrator);
        services.AddSingleton(_contextCreatorService);
        var sut = new AdapterTriggerContext(services.BuildServiceProvider(), TenantId,
            OctoObjectId.GenerateNewId(), _pipelineRtEntityId, A.Fake<INodeContext>(), A.Fake<IGlobalConfiguration>());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow)));
    }

    [Fact]
    public async Task StartExecutePipelineAsync_ReportsTheStartBeforeTheContextIsCreated()
    {
        // AB#5493: the order is the fix — a start reported after context creation is a start
        // never reported when context creation throws.
        var etlContext = A.Fake<IEtlContext>();
        A.CallTo(() => etlContext.Properties).Returns(new Dictionary<string, object?>());
        A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                A<PipelineRegistration>._, A<ExecutePipelineOptions>._, A<Guid>._))
            .Returns(Task.FromResult(etlContext));

        var executionId = await _sut.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow));
        await _sut.EndExecutePipelineAsync(executionId);

        A.CallTo(() => _executionReporter.ReportExecutionStartAsync(
                _pipelineRtEntityId, executionId, A<PipelineTriggerType>._, A<DateTime>._, A<string?>._))
            .MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => _contextCreatorService.CreateEtlContext<IEtlContext>(
                    _pipelineRegistration, A<ExecutePipelineOptions>._, executionId))
                .MustHaveHappenedOnceExactly());
    }
}
