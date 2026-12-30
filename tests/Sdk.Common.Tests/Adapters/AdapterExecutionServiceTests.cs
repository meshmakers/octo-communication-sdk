using Bogus;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.Adapters;

public class AdapterExecutionServiceTests
{
    private readonly IAdapterHubClient _hubClient;
    private readonly IAdapterService _adapterService;
    private readonly IAdapterHubCallbackService _callbackService;
    private readonly IPipelineRegistryService _pipelineRegistryService;
    private readonly IPipelineExecutionReporter _executionReporter;
    private readonly IOptions<AdapterOptions> _adapterOptions;
    private readonly AdapterHubRegistrationState _registrationState;
    private readonly AdapterExecutionService _service;

    public AdapterExecutionServiceTests()
    {
        _hubClient = A.Fake<IAdapterHubClient>();
        _adapterService = A.Fake<IAdapterService>();
        _callbackService = A.Fake<IAdapterHubCallbackService>();
        _pipelineRegistryService = A.Fake<IPipelineRegistryService>();
        _executionReporter = A.Fake<IPipelineExecutionReporter>();
        _registrationState = new AdapterHubRegistrationState();

        // The hub client fake reports no connection by default, which would hand every registration
        // back to the reconnect loop before it is invoked.
        A.CallTo(() => _hubClient.IsAlive).Returns(true);

        var adapterRtId = OctoObjectId.GenerateNewId().ToString();
        _adapterOptions = Options.Create(new AdapterOptions
        {
            AdapterRtId = adapterRtId,
            AdapterCkTypeId = "System.Communication/Adapter",
            DedicatedTenantId = "testTenant",
            CommunicationControllerServicesUri = "https://localhost:5015"
        });

        var applicationLifetime = A.Fake<IHostApplicationLifetime>();
        var lifetimeManagement = new AdapterLifetimeManagement(applicationLifetime);

        _service = new AdapterExecutionService(
            _hubClient,
            _adapterOptions,
            _adapterService,
            _callbackService,
            lifetimeManagement,
            _pipelineRegistryService,
            _executionReporter,
            registrationState: _registrationState);

        // Keep the registration retry from putting real seconds into every test.
        _service.RegistrationRetryBaseDelay = TimeSpan.FromMilliseconds(1);
    }

    private AdapterConfigurationDto CreateTestAdapterConfiguration()
    {
        var rtEntityId = new RtEntityId("System.Communication/Adapter", OctoObjectId.GenerateNewId());
        return new AdapterConfigurationDto(rtEntityId, null, new List<PipelineConfigurationDto>());
    }

    [Fact]
    public async Task StartAsync_ReconnectFunction_WhenSendDeploymentThrowsObjectDisposed_DoesNotThrow()
    {
        // Arrange: capture the reconnect function from StartAsync -> StartCommunicationAsync -> _hubClient.StartAsync
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());

        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);

        // Initial start succeeds
        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        // Now simulate reconnect where SendDeploymentUpdateResultAsync throws ObjectDisposedException
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _executionReporter.GetInterruptedExecutionIdsAsync())
            .Returns(Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()));
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Throws(new ObjectDisposedException("HubConnection"));

        // Act: invoke the reconnect function (isReconnect=true) - should NOT throw
        var exception = await Record.ExceptionAsync(() => capturedReconnectFunc(true));

        // Assert: the ObjectDisposedException is caught and does not propagate
        Assert.Null(exception);
    }

    [Fact]
    public async Task StartAsync_ReconnectFunction_WhenRegisterThrows_ReportsBestEffortAndRethrows()
    {
        // Arrange
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        // Now on reconnect: RegisterAdapterAsync throws, and error reporting also throws
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Throws(new InvalidOperationException("Registration failed"));
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Throws(new ObjectDisposedException("HubConnection"));

        // Act & Assert: the failed error report is swallowed (best effort), but the ORIGINAL
        // registration failure must propagate — the SignalR reconnect loop uses it to keep
        // retrying. Swallowing it made the loop treat a failed registration as success and exit,
        // leaving the adapter permanently unregistered (AB#4805).
        var exception = await Record.ExceptionAsync(() => capturedReconnectFunc(true));

        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal("Registration failed", exception.Message);
    }

    /// <summary>
    /// AB#5409: on a reconnect after a long controller outage the register invoke races the
    /// connection state and throws "InvokeCoreAsync cannot be called if the connection is not
    /// active". Before the fix that single throw ended the registration - the adapter stayed
    /// connected-but-unregistered and every controller push (configuration, DeployDataFlow,
    /// HTTP activator) silently went nowhere until the pod was restarted. The attempt must be
    /// retried in place and end in a registered adapter.
    /// </summary>
    [Fact]
    public async Task StartAsync_Reconnect_WhenFirstRegistrationAttemptThrows_RetriesAndEndsRegistered()
    {
        // Arrange: get through the initial startup and capture the (re)connect function
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._,
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        A.CallTo(() => _executionReporter.GetInterruptedExecutionIdsAsync())
            .Returns(Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()));

        // The first reconnect registration hits the race, the second one succeeds.
        var attempts = 0;
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .ReturnsLazily(() =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new InvalidOperationException(
                        "The 'InvokeCoreAsync' method cannot be called if the connection is not active");
                }

                return Task.FromResult(CreateTestAdapterConfiguration());
            });

        // Act
        await capturedReconnectFunc(true);

        // Assert
        Assert.Equal(2, attempts);
        Assert.True(_registrationState.IsRegistered);
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(
                A<RtEntityId>._,
                A<DeploymentResult>.That.Matches(r => r.IsSuccess)))
            .MustHaveHappenedOnceOrMore();
    }

    /// <summary>
    /// AB#5409: when every bounded attempt fails, the adapter must be marked NOT registered (so the
    /// readiness probe and the recovery watchdog can see it) and the failure must still propagate -
    /// only the SignalR reconnect loop can force-stop and re-establish the connection (AB#4805).
    /// </summary>
    [Fact]
    public async Task StartAsync_Reconnect_WhenAllRegistrationAttemptsFail_MarksNotRegisteredAndRethrows()
    {
        // Arrange
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._,
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        // The fake hub client never invokes the captured function, so run the initial-start path
        // once to get a first successful registration on the record.
        await capturedReconnectFunc(false);
        Assert.True(_registrationState.IsRegistered);

        var attempts = 0;
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .ReturnsLazily<Task<AdapterConfigurationDto>>(() =>
            {
                attempts++;
                throw new InvalidOperationException(
                    "The 'InvokeCoreAsync' method cannot be called if the connection is not active");
            });

        // Act
        var exception = await Record.ExceptionAsync(() => capturedReconnectFunc(true));

        // Assert: bounded retry, no silent success, state reflects reality
        Assert.Equal(_service.RegistrationMaxAttempts, attempts);
        Assert.IsType<InvalidOperationException>(exception);
        Assert.False(_registrationState.IsRegistered);
        Assert.True(_registrationState.HasEverRegistered);
        Assert.NotNull(_registrationState.LastFailureMessage);
    }

    [Fact]
    public async Task StartAsync_ReconnectFunction_SuccessfulReconnect_SendsDeploymentResult()
    {
        // Arrange
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        // Setup for reconnect
        A.CallTo(() => _executionReporter.GetInterruptedExecutionIdsAsync())
            .Returns(Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()));
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Returns(Task.CompletedTask);

        // Act
        await capturedReconnectFunc(true);

        // Assert: deployment result was sent with success
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(
                A<RtEntityId>._,
                A<DeploymentResult>.That.Matches(r => r.IsSuccess)))
            .MustHaveHappenedOnceOrMore();
    }

    [Fact]
    public async Task StartAsync_ReconnectFunction_HandlesInterruptedExecutions()
    {
        // Arrange
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        // Setup for reconnect with interrupted executions
        var executionId = Guid.NewGuid();
        A.CallTo(() => _executionReporter.GetInterruptedExecutionIdsAsync())
            .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { executionId.ToString() }));
        A.CallTo(() => _executionReporter.ReportInterruptedExecutionResultAsync(
                A<Guid>._, A<PipelineExecutionStatus>._, A<DateTime>._, A<int>._, A<string?>._))
            .Returns(Task.CompletedTask);
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Returns(Task.CompletedTask);

        // Act
        await capturedReconnectFunc(true);

        // Assert: interrupted execution was reported
        A.CallTo(() => _executionReporter.ReportInterruptedExecutionResultAsync(
                executionId,
                A<PipelineExecutionStatus>._,
                A<DateTime>._,
                A<int>._,
                A<string?>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task StartAsync_FreshStartup_ResolvesOrphanedExecutions()
    {
        // AB#4280: a fresh adapter process (isReconnect=false) must ask the controller to fail any
        // of its executions that predate the process, since their in-memory tasks were lost on
        // restart. The reconnect path (isReconnect=true) must NOT trigger orphan resolution — there
        // the live local tasks are still owned by this process.
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);
        A.CallTo(() => _executionReporter.FailOrphanedExecutionsAsync(A<DateTime>._))
            .Returns(Task.FromResult(0));
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Returns(Task.CompletedTask);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        // Act: fresh startup (not a reconnect)
        await capturedReconnectFunc(false);

        // Assert: orphan resolution was requested exactly once for the fresh process.
        A.CallTo(() => _executionReporter.FailOrphanedExecutionsAsync(A<DateTime>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task StartAsync_Reconnect_DoesNotResolveOrphanedExecutions()
    {
        // The reconnect path keeps its live local tasks; orphan resolution must not run there.
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _executionReporter.GetInterruptedExecutionIdsAsync())
            .Returns(Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()));
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Returns(Task.CompletedTask);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        // Act: reconnect
        await capturedReconnectFunc(true);

        // Assert: no orphan resolution on reconnect
        A.CallTo(() => _executionReporter.FailOrphanedExecutionsAsync(A<DateTime>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task AdapterConfigurationUpdatedAsync_UsesSelectivePipelineUpdate()
    {
        // Arrange
        var deploymentResultSent = new TaskCompletionSource<bool>();

        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Invokes(() => deploymentResultSent.TrySetResult(true))
            .Returns(Task.CompletedTask);
        A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                A<string>._, A<ICollection<PipelineConfigurationDto>>._, A<List<DeploymentUpdateErrorMessageDto>>._))
            .Returns(true);

        var configuration = CreateTestAdapterConfiguration();

        // Act - runs on background thread
        await _service.AdapterConfigurationUpdatedAsync("testTenant", configuration);

        // Wait for the background task to complete
        var completed = await Task.WhenAny(deploymentResultSent.Task, Task.Delay(5000, TestContext.Current.CancellationToken));
        Assert.Equal(deploymentResultSent.Task, completed);

        // Assert: UpdatePipelinesAsync was called instead of Shutdown+Startup
        A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                "testTenant",
                configuration.Pipelines,
                A<List<DeploymentUpdateErrorMessageDto>>._))
            .MustHaveHappenedOnceExactly();

        // Assert: ShutdownAsync and StartupAsync were NOT called
        A.CallTo(() => _adapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .MustNotHaveHappened();

        // Assert: Deployment result was sent
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(
                A<RtEntityId>._,
                A<DeploymentResult>.That.Matches(r => r.IsSuccess)))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task AdapterConfigurationUpdatedAsync_NotifiesAdapterServiceBeforePipelineUpdate()
    {
        // Arrange
        var deploymentResultSent = new TaskCompletionSource<bool>();

        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Invokes(() => deploymentResultSent.TrySetResult(true))
            .Returns(Task.CompletedTask);
        A.CallTo(() => _adapterService.ConfigurationUpdatedAsync(
                A<string>._, A<AdapterConfigurationDto>._, A<CancellationToken>._))
            .Returns(Task.CompletedTask);
        A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                A<string>._, A<ICollection<PipelineConfigurationDto>>._, A<List<DeploymentUpdateErrorMessageDto>>._))
            .Returns(true);

        var configuration = CreateTestAdapterConfiguration();

        // Act - runs on background thread
        await _service.AdapterConfigurationUpdatedAsync("testTenant", configuration);

        var completed = await Task.WhenAny(deploymentResultSent.Task, Task.Delay(5000, TestContext.Current.CancellationToken));
        Assert.Equal(deploymentResultSent.Task, completed);

        // Assert: the adapter service is notified of the adapter-level configuration update BEFORE
        // the selective pipeline update runs, so a (re)registered pipeline sees the new configuration.
        A.CallTo(() => _adapterService.ConfigurationUpdatedAsync(
                "testTenant", configuration, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                    "testTenant", configuration.Pipelines, A<List<DeploymentUpdateErrorMessageDto>>._))
                .MustHaveHappenedOnceExactly());
    }

    [Fact]
    public async Task AdapterConfigurationUpdatedAsync_LockTimeout_UpdateIsAppliedByInProgressUpdate()
    {
        // AB#4559: an update that runs into the configuration-update lock timeout must not be
        // discarded. It stays queued (last-writer-wins) and is drained by the in-progress update.
        _service.ConfigurationUpdateLockTimeout = TimeSpan.FromMilliseconds(100);

        var firstUpdateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var appliedPipelines = new List<ICollection<PipelineConfigurationDto>>();

        A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                A<string>._, A<ICollection<PipelineConfigurationDto>>._, A<List<DeploymentUpdateErrorMessageDto>>._))
            .ReturnsLazily(async (string _, ICollection<PipelineConfigurationDto> pipelines,
                List<DeploymentUpdateErrorMessageDto> _) =>
            {
                lock (appliedPipelines)
                {
                    appliedPipelines.Add(pipelines);
                }

                firstUpdateEntered.TrySetResult();
                await releaseFirstUpdate.Task;
                return true;
            });

        var firstConfiguration = CreateTestAdapterConfiguration();
        var secondConfiguration = CreateTestAdapterConfiguration();

        // Act: first update blocks inside the pipeline update while holding the lock
        await _service.AdapterConfigurationUpdatedAsync("testTenant", firstConfiguration);
        var entered = await Task.WhenAny(firstUpdateEntered.Task, Task.Delay(5000, TestContext.Current.CancellationToken));
        Assert.Equal(firstUpdateEntered.Task, entered);

        // Second update arrives, waits on the lock and runs into the 100ms timeout
        await _service.AdapterConfigurationUpdatedAsync("testTenant", secondConfiguration);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        // Unblock the first update; it must drain and apply the queued second update
        releaseFirstUpdate.TrySetResult();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            lock (appliedPipelines)
            {
                if (appliedPipelines.Contains(secondConfiguration.Pipelines))
                {
                    break;
                }
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        // Assert: both configurations were applied, the timed-out one was NOT discarded
        lock (appliedPipelines)
        {
            Assert.Equal(2, appliedPipelines.Count);
            Assert.Same(firstConfiguration.Pipelines, appliedPipelines[0]);
            Assert.Same(secondConfiguration.Pipelines, appliedPipelines[1]);
        }

        // And no failure result was sent for the lock timeout
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(
                A<RtEntityId>._,
                A<DeploymentResult>.That.Matches(r => !r.IsSuccess)))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task InitialStartup_HoldsConfigurationLock_ReconcilePushIsAppliedAfterStartup()
    {
        // Regression guard (AB#4806): the register-return configuration (applied via
        // Shutdown+Startup in the reconnect function) and the controller's reconcile push
        // (AdapterConfigurationUpdatedAsync, fired on every registration since AB#4594) used to
        // race — pipelines got registered twice and orphaned bus consumers blocked the exclusive
        // command queues with RESOURCE_LOCKED. The initial startup must hold the configuration
        // update lock; a push arriving meanwhile is parked and applied strictly AFTER startup.
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());

        var startupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._,
                A<CancellationToken>._))
            .ReturnsLazily(async (AdapterStartup _, List<DeploymentUpdateErrorMessageDto> _, CancellationToken _) =>
            {
                startupEntered.TrySetResult();
                await releaseStartup.Task;
                return true;
            });
        A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                A<string>._, A<ICollection<PipelineConfigurationDto>>._, A<List<DeploymentUpdateErrorMessageDto>>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        // Act: initial registration runs and blocks inside StartupAsync while holding the lock
        var initialStartupTask = capturedReconnectFunc!(false);
        var entered = await Task.WhenAny(startupEntered.Task, Task.Delay(5000, TestContext.Current.CancellationToken));
        Assert.Equal(startupEntered.Task, entered);

        // A reconcile push arrives while startup is still running
        var pushedConfiguration = CreateTestAdapterConfiguration();
        await _service.AdapterConfigurationUpdatedAsync("testTenant", pushedConfiguration);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        // The push must NOT have been applied concurrently with the running startup
        A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                A<string>._, A<ICollection<PipelineConfigurationDto>>._, A<List<DeploymentUpdateErrorMessageDto>>._))
            .MustNotHaveHappened();

        // Unblock startup — the parked push must now be applied exactly once
        releaseStartup.TrySetResult();
        await initialStartupTask;

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                        "testTenant", pushedConfiguration.Pipelines, A<List<DeploymentUpdateErrorMessageDto>>._))
                    .MustHaveHappenedOnceExactly();
                break;
            }
            catch (FakeItEasy.ExpectationException)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }

        A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(
                "testTenant", pushedConfiguration.Pipelines, A<List<DeploymentUpdateErrorMessageDto>>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task PreUpdateTenantAsync_StopsAndRestartsAdapter()
    {
        // Arrange
        var shutdownCalled = new TaskCompletionSource<bool>();
        Func<bool, Task>? capturedReconnectFunc = null;

        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .Returns(Task.CompletedTask);
        A.CallTo(() => _executionReporter.GetInterruptedExecutionIdsAsync())
            .Returns(Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()));
        A.CallTo(() => _adapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
            .Invokes(() => shutdownCalled.TrySetResult(true))
            .Returns(Task.CompletedTask);

        // Initial start
        await _service.StartAsync(CancellationToken.None);

        // Act - PreUpdateTenantAsync runs on a background thread
        await _service.PreUpdateTenantAsync("testTenant");

        // Wait for the background task to call ShutdownAsync
        var completed = await Task.WhenAny(shutdownCalled.Task, Task.Delay(5000, TestContext.Current.CancellationToken));
        Assert.Equal(shutdownCalled.Task, completed);

        // Assert: ShutdownAsync was called (from StopAsync)
        A.CallTo(() => _adapterService.ShutdownAsync(
                A<AdapterShutdown>.That.Matches(s => s.TenantId == "testTenant"),
                A<CancellationToken>._))
            .MustHaveHappened();
    }

    /// <summary>
    /// AB#5827: PreUpdateTenant is how the controller says "your registration is gone, restart and
    /// register again" — for a tenant update and, since AB#5827, for a registration it found
    /// orphaned. The adapter must stop reporting itself registered at once, not only at the end of
    /// a shutdown that may take minutes; readiness and the recovery watchdog read this state.
    /// </summary>
    [Fact]
    public async Task PreUpdateTenantAsync_MarksNotRegisteredBeforeTheShutdownCompletes()
    {
        // Arrange: a registered adapter whose shutdown hangs until released
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._,
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        await capturedReconnectFunc!(false);
        Assert.True(_registrationState.IsRegistered);

        var shutdownEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseShutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => _adapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
            .ReturnsLazily(async () =>
            {
                shutdownEntered.TrySetResult();
                await releaseShutdown.Task;
            });

        // Act
        await _service.PreUpdateTenantAsync("testTenant");
        await shutdownEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Assert: not registered while the shutdown is still running, with a reason for the health output
        Assert.False(_registrationState.IsRegistered);
        Assert.True(_registrationState.HasEverRegistered);
        Assert.Contains("register again", _registrationState.LastFailureMessage);

        releaseShutdown.SetResult();
    }

    /// <summary>
    /// AB#11359: between the shutdown and the new registration all pipelines are missing. The update is announced for that
    /// time, so that starts that wait for their turn keep their place.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreUpdateTenantAsync_AnnouncesTheUpdateUntilTheRestartIsThrough(bool everyStartFails)
    {
        _service.TenantUpdateBaseDelay = TimeSpan.FromMilliseconds(10);
        if (everyStartFails)
        {
            A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
                .Throws(new InvalidOperationException("no hub"));
        }

        var update = A.Fake<IDisposable>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => _pipelineRegistryService.BeginUpdate()).Returns(update);
        A.CallTo(() => update.Dispose()).Invokes(() => ended.TrySetResult());
        var shutdownEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseShutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => _adapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
            .ReturnsLazily(async () =>
            {
                shutdownEntered.TrySetResult();
                await releaseShutdown.Task;
            });

        await _service.PreUpdateTenantAsync("testTenant");
        await shutdownEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        A.CallTo(() => _pipelineRegistryService.BeginUpdate()).MustHaveHappenedOnceExactly();
        Assert.False(ended.Task.IsCompleted);
        releaseShutdown.SetResult();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .MustHaveHappened(everyStartFails ? 3 : 1, Times.Exactly);
    }

    private System.Threading.SemaphoreSlim GetConfigurationUpdateLock()
    {
        var field = typeof(AdapterExecutionService).GetField("_configurationUpdateLock",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        return (System.Threading.SemaphoreSlim)field!.GetValue(_service)!;
    }

    [Fact]
    public async Task StartAsync_WhenStopWasRequestedBeforeTheStart_EndsWithoutContactingTheHubOrReportingAFailure()
    {
        // AB#10402: a stop requested before communication started is a normal shutdown.
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.StartAsync(stopping.Token));

        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task StartAsync_WhenStoppedWhileConnectingToTheHub_EndsWithoutReportingAFailedDeployment()
    {
        // AB#10402: the stop lands while the hub connection is still being established. Before the fix
        // the cancellation was logged as an initialization ERROR and reported as a failed deployment.
        using var stopping = new CancellationTokenSource();
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .ReturnsLazily(async (Func<bool, Task> _, CancellationToken token) =>
            {
                await stopping.CancelAsync();
                token.ThrowIfCancellationRequested();
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.StartAsync(stopping.Token));

        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._, A<DeploymentResult>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task StartAsync_WhenTheHubConnectionIsCanceledWithoutAStopRequest_StillReportsAFailedDeployment()
    {
        // The AB#10402 exemption covers only a requested stop: a cancellation the adapter did not ask
        // for stays a failed initialization.
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.StartAsync(CancellationToken.None));

        A.CallTo(() => _hubClient.SendDeploymentUpdateResultAsync(A<RtEntityId>._,
                A<DeploymentResult>.That.Matches(result => !result.IsSuccess)))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task StopAsync_WhenShutdownHangs_ProceedsAfterTimeoutAndStopsHubClient()
    {
        // Regression guard (AB#4876): an adapter ShutdownAsync stuck in an unbounded await froze
        // the nightly PreUpdateTenant restart for days — the hub client was never stopped or
        // restarted and the adapter sat without a hub connection until a pod restart.
        _service.AdapterShutdownTimeout = TimeSpan.FromMilliseconds(100);
        A.CallTo(() => _adapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
            .Returns(new TaskCompletionSource<bool>().Task);

        var stopTask = _service.StopAsync(CancellationToken.None);
        var completed = await Task.WhenAny(stopTask, Task.Delay(5000, TestContext.Current.CancellationToken));

        Assert.Equal(stopTask, completed);
        A.CallTo(() => _hubClient.StopAsync()).MustHaveHappened();
    }

    [Fact]
    public async Task StopAsync_HoldsConfigurationUpdateLockDuringShutdown()
    {
        // Regression guard (AB#4876): the PreUpdateTenant restart's shutdown ran concurrently
        // with a configuration update's pipeline-registry mutation and hung. StopAsync must
        // serialize its shutdown with the configuration update lock.
        var lockHeldDuringShutdown = false;
        A.CallTo(() => _adapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                lockHeldDuringShutdown = GetConfigurationUpdateLock().CurrentCount == 0;
                return Task.CompletedTask;
            });

        await _service.StopAsync(CancellationToken.None);

        Assert.True(lockHeldDuringShutdown);
        Assert.Equal(1, GetConfigurationUpdateLock().CurrentCount);
    }

    [Fact]
    public async Task StopAsync_WhenConfigurationUpdateLockHeld_ProceedsAfterTimeout()
    {
        // A configuration update stuck while holding the lock must not freeze the stop path —
        // after the bounded wait the shutdown proceeds without the lock (AB#4876).
        _service.ConfigurationUpdateLockTimeout = TimeSpan.FromMilliseconds(100);
        await GetConfigurationUpdateLock().WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            var stopTask = _service.StopAsync(CancellationToken.None);
            var completed = await Task.WhenAny(stopTask, Task.Delay(5000, TestContext.Current.CancellationToken));

            Assert.Equal(stopTask, completed);
            A.CallTo(() => _adapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
                .MustHaveHappened();
            A.CallTo(() => _hubClient.StopAsync()).MustHaveHappened();
        }
        finally
        {
            GetConfigurationUpdateLock().Release();
        }
    }

    [Fact]
    public async Task StopAsync_WhenUnregisterHangs_ProceedsAfterTimeout()
    {
        // The unregister hub invoke over a half-dead connection must not block the restart
        // sequence (AB#4876) — the hub client still gets stopped.
        _service.HubInvokeTimeout = TimeSpan.FromMilliseconds(100);
        A.CallTo(() => _hubClient.UnRegisterAdapterAsync(A<RtEntityId>._))
            .Returns(new TaskCompletionSource<bool>().Task);

        var stopTask = _service.StopAsync(CancellationToken.None);
        var completed = await Task.WhenAny(stopTask, Task.Delay(5000, TestContext.Current.CancellationToken));

        Assert.Equal(stopTask, completed);
        A.CallTo(() => _hubClient.StopAsync()).MustHaveHappened();
    }

    [Fact]
    public async Task StartAsync_ReconnectFunction_InitialStart_WhenLockHeld_ThrowsTimeout()
    {
        // A lock holder stuck forever used to freeze the SignalR start loop silently with no
        // recovery (AB#4876). The bounded wait turns that into a visible, retryable failure.
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        _service.ConfigurationUpdateLockTimeout = TimeSpan.FromMilliseconds(100);
        await GetConfigurationUpdateLock().WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            var exception = await Record.ExceptionAsync(() => capturedReconnectFunc!(false));
            Assert.IsType<TimeoutException>(exception);
        }
        finally
        {
            GetConfigurationUpdateLock().Release();
        }
    }

    [Fact]
    public async Task StartAsync_ReconnectFunction_InitialStart_WhenShutdownHangs_ProceedsToStartup()
    {
        // A hung pre-startup shutdown must not freeze the initial registration — after the
        // bounded wait the startup proceeds (pipeline registration replaces stale registrations
        // idempotently), instead of leaving the adapter without a hub connection (AB#4876).
        _service.AdapterShutdownTimeout = TimeSpan.FromMilliseconds(100);
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
            .Returns(new TaskCompletionSource<bool>().Task);
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._,
                A<CancellationToken>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        var runTask = capturedReconnectFunc!(false);
        var completed = await Task.WhenAny(runTask, Task.Delay(5000, TestContext.Current.CancellationToken));

        Assert.Equal(runTask, completed);
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._, A<List<DeploymentUpdateErrorMessageDto>>._,
                A<CancellationToken>._))
            .MustHaveHappened();
    }

    [Fact]
    public async Task InitialStartup_ReconcilePushArrivingDuringRegister_IsAppliedOnlyAfterStartup()
    {
        // AB#4968: the controller fires a reconcile configuration push from inside the register
        // RPC. When that push won the configuration update lock before the initial startup took
        // it, it registered every pipeline on an adapter whose event hub had never started; the
        // ensure-shutdown then hung stopping those triggers, and its abandoned continuation kept
        // the pipeline registry lock forever - Configured with zero routes, no recovery. The lock
        // is therefore taken BEFORE the register invoke: a push arriving mid-registration parks
        // in the pending slot and is drained only after StartupAsync completed.
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);

        var pushConfiguration = CreateTestAdapterConfiguration();
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .ReturnsLazily(_ =>
            {
                // Simulate the controller-side reconcile push fired inside the register RPC. The
                // callback itself returns immediately (the apply runs on a background task).
                _service.AdapterConfigurationUpdatedAsync("testTenant", pushConfiguration)
                    .GetAwaiter().GetResult();
                // Keep the register invoke in flight until the push's background task has parked its
                // update; a fixed delay lost that race on a loaded machine.
                var pushParked = SpinWait.SpinUntil(() => _service.HasPendingConfigurationUpdate,
                    TimeSpan.FromSeconds(10));
                return pushParked
                    ? Task.FromResult(CreateTestAdapterConfiguration())
                    : Task.FromException<AdapterConfigurationDto>(
                        new TimeoutException("The reconcile push was not parked within 10 s"));
            });

        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._,
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);
        A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(A<string>._,
                A<ICollection<PipelineConfigurationDto>>._, A<List<DeploymentUpdateErrorMessageDto>>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);

        await capturedReconnectFunc!(false);

        // The parked push is drained exactly once, and only after the initial startup ran.
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._,
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => _pipelineRegistryService.UpdatePipelinesAsync(A<string>._,
                    A<ICollection<PipelineConfigurationDto>>._, A<List<DeploymentUpdateErrorMessageDto>>._))
                .MustHaveHappenedOnceExactly());
    }

    // ---- Registration after a controller restart: no wait on a dead connection ----

    private async Task<Func<bool, Task>> RegisteredReconnectFunctionAsync()
    {
        Func<bool, Task>? capturedReconnectFunc = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => capturedReconnectFunc = func)
            .Returns(Task.CompletedTask);
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(CreateTestAdapterConfiguration());
        A.CallTo(() => _adapterService.StartupAsync(A<AdapterStartup>._,
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .Returns(true);

        await _service.StartAsync(CancellationToken.None);
        Assert.NotNull(capturedReconnectFunc);
        await capturedReconnectFunc(false);
        Assert.True(_registrationState.IsRegistered);
        Fake.ClearRecordedCalls(_hubClient);
        return capturedReconnectFunc;
    }

    [Fact]
    public async Task Reconnect_ConnectionNotActive_IsHandedBackToTheReconnectLoopAtOnce()
    {
        var reconnect = await RegisteredReconnectFunctionAsync();
        A.CallTo(() => _hubClient.IsAlive).Returns(false);
        // The retry delay must not be what makes this fast.
        _service.RegistrationRetryBaseDelay = TimeSpan.FromSeconds(30);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var exception = await Record.ExceptionAsync(() => reconnect(true));
        stopwatch.Stop();

        Assert.IsType<AdapterException>(exception);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"took {stopwatch.Elapsed}");
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._)).MustNotHaveHappened();
        Assert.False(_registrationState.IsRegistered);
    }

    [Fact]
    public async Task Reconnect_ConnectionDroppedAfterAFailedAttempt_IsNotRetriedInPlace()
    {
        var reconnect = await RegisteredReconnectFunctionAsync();
        _service.RegistrationRetryBaseDelay = TimeSpan.FromSeconds(30);
        var alive = true;
        A.CallTo(() => _hubClient.IsAlive).ReturnsLazily(() => alive);
        var attempts = 0;
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .ReturnsLazily<Task<AdapterConfigurationDto>>(() =>
            {
                attempts++;
                alive = false; // the server closes the connection while the controller starts
                throw new InvalidOperationException("Tenant not enabled");
            });

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var exception = await Record.ExceptionAsync(() => reconnect(true));
        stopwatch.Stop();

        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal(1, attempts);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task Reconnect_AfterAControllerRestart_ReRegistersWithin10Seconds()
    {
        var reconnect = await RegisteredReconnectFunctionAsync();
        // Production back-off: the default of a fresh service, not the override of this fixture.
        _service.RegistrationRetryBaseDelay = new AdapterExecutionService(_hubClient, _adapterOptions,
            _adapterService, _callbackService, new AdapterLifetimeManagement(A.Fake<IHostApplicationLifetime>()),
            _pipelineRegistryService, _executionReporter).RegistrationRetryBaseDelay;

        // The controller restarts: the connection is alive but the hub refuses the registration twice, then the
        // connection drops; the reconnect loop opens a new one (at most 4 s later) and the registration succeeds.
        var alive = true;
        A.CallTo(() => _hubClient.IsAlive).ReturnsLazily(() => alive);
        var attempts = 0;
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .ReturnsLazily<Task<AdapterConfigurationDto>>(() =>
            {
                attempts++;
                if (attempts <= 2)
                {
                    throw new InvalidOperationException("Tenant not enabled");
                }

                if (attempts == 3)
                {
                    alive = false;
                    throw new InvalidOperationException(
                        "The 'InvokeCoreAsync' method cannot be called if the connection is not active");
                }

                return Task.FromResult(CreateTestAdapterConfiguration());
            });
        var reconnectLoopDelay = TimeSpan.FromSeconds(4); // upper bound of the SignalR client's reconnect delay

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<Exception>(() => reconnect(true));
        alive = true; // the reconnect loop started a new connection
        await reconnect(true);
        stopwatch.Stop();

        Assert.True(_registrationState.IsRegistered);
        Assert.Equal(4, attempts);
        Assert.True(stopwatch.Elapsed + reconnectLoopDelay < TimeSpan.FromSeconds(10),
            $"registered after {stopwatch.Elapsed} plus at most {reconnectLoopDelay} of the reconnect loop");
    }

    // ---- Registration timeout from the adapter options ----

    private AdapterExecutionService CreateServiceWith(AdapterOptions options) =>
        new(_hubClient, Options.Create(options), _adapterService, _callbackService,
            new AdapterLifetimeManagement(A.Fake<IHostApplicationLifetime>()), _pipelineRegistryService,
            _executionReporter);

    [Fact]
    public void HubRegistrationTimeout_DefaultsTo300Seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(300), new AdapterOptions().HubRegistrationTimeout);
        Assert.Equal(TimeSpan.FromSeconds(300), CreateServiceWith(new AdapterOptions()).RegisterInvokeTimeout);
    }

    [Fact]
    public void HubRegistrationTimeout_ConfiguredValue_IsTheRegisterInvokeTimeout()
    {
        var options = new AdapterOptions();
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Adapter:HubRegistrationTimeout"] = "00:12:30" })
            .Build()
            .GetSection("Adapter")
            .Bind(options);

        Assert.Equal(TimeSpan.FromSeconds(750), options.HubRegistrationTimeout);
        Assert.Equal(TimeSpan.FromSeconds(750), CreateServiceWith(options).RegisterInvokeTimeout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void HubRegistrationTimeout_NotPositive_FallsBackToTheDefault(int seconds)
    {
        var service = CreateServiceWith(new AdapterOptions { HubRegistrationTimeout = TimeSpan.FromSeconds(seconds) });

        Assert.Equal(AdapterOptions.DefaultHubRegistrationTimeout, service.RegisterInvokeTimeout);
    }

    [Fact]
    public async Task Register_ConfiguredTimeout_BoundsEachAttempt()
    {
        var service = CreateServiceWith(new AdapterOptions
        {
            AdapterRtId = OctoObjectId.GenerateNewId().ToString(),
            AdapterCkTypeId = "System.Communication/Adapter",
            DedicatedTenantId = "testTenant",
            HubRegistrationTimeout = TimeSpan.FromMilliseconds(200)
        });
        service.RegistrationRetryBaseDelay = TimeSpan.FromMilliseconds(1);
        Func<bool, Task>? reconnect = null;
        A.CallTo(() => _hubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
            .Invokes((Func<bool, Task> func, CancellationToken _) => reconnect = func)
            .Returns(Task.CompletedTask);
        // The controller never answers.
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .Returns(new TaskCompletionSource<AdapterConfigurationDto>().Task);
        await service.StartAsync(CancellationToken.None);
        Assert.NotNull(reconnect);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var exception = await Record.ExceptionAsync(() => reconnect(true));
        stopwatch.Stop();

        // Three attempts of 200 ms each, not 3 x 300 s.
        Assert.IsType<TimeoutException>(exception);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(550), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Register_AfterATimeout_WaitsForTheRunningCallInsteadOfSendingANewOne()
    {
        var reconnect = await RegisteredReconnectFunctionAsync();
        _service.RegisterInvokeTimeout = TimeSpan.FromMilliseconds(300);
        var answer = new TaskCompletionSource<AdapterConfigurationDto>();
        var calls = 0;
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .ReturnsLazily(() =>
            {
                calls++;
                return answer.Task;
            });
        // The controller answers the first call during the second attempt.
        _service.RegistrationRetryBaseDelay = TimeSpan.FromMilliseconds(50);
        _ = Task.Delay(TimeSpan.FromMilliseconds(400), TestContext.Current.CancellationToken).ContinueWith(_ => answer.SetResult(CreateTestAdapterConfiguration()),
            TestContext.Current.CancellationToken);

        await reconnect(true);

        Assert.Equal(1, calls);
        Assert.True(_registrationState.IsRegistered);
    }

    [Fact]
    public async Task Register_RunningCallFailsAfterATimeout_NextAttemptSendsANewCall()
    {
        var reconnect = await RegisteredReconnectFunctionAsync();
        _service.RegisterInvokeTimeout = TimeSpan.FromMilliseconds(300);
        var firstAnswer = new TaskCompletionSource<AdapterConfigurationDto>();
        var calls = 0;
        A.CallTo(() => _hubClient.RegisterAdapterAsync(A<RtEntityId>._))
            .ReturnsLazily(() =>
            {
                calls++;
                return calls == 1 ? firstAnswer.Task : Task.FromResult(CreateTestAdapterConfiguration());
            });
        // Attempt 1 times out; the call then fails, so attempt 2 sees the failure and attempt 3 sends a new call.
        _service.RegistrationRetryBaseDelay = TimeSpan.FromMilliseconds(1);
        _ = Task.Delay(TimeSpan.FromMilliseconds(450), TestContext.Current.CancellationToken)
            .ContinueWith(_ => firstAnswer.SetException(new InvalidOperationException("Tenant not enabled")),
                TestContext.Current.CancellationToken);

        await reconnect(true);

        Assert.Equal(2, calls);
        Assert.True(_registrationState.IsRegistered);
    }
}
