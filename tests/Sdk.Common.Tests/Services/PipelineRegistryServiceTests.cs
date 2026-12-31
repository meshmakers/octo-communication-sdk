using Bogus;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.Tests.Services;

public class PipelineRegistryServiceTests
{
    private readonly Faker _faker = new();
    private readonly IServiceProvider _serviceProvider;
    private readonly IPipelineConfigurationSerializer _configurationSerializer;
    private readonly PipelineRegistryService _service;
    private readonly ILoggerFactory _loggerFactory;

    public PipelineRegistryServiceTests(ITestOutputHelper testOutputHelper)
    {
        _serviceProvider = A.Fake<IServiceProvider>();
        _configurationSerializer = A.Fake<IPipelineConfigurationSerializer>();
        _loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.AddXUnit(testOutputHelper); // Redirect logs to xUnit test output
        });

        _service = new PipelineRegistryService(_loggerFactory.CreateLogger<PipelineRegistryService>(), _serviceProvider,
            _configurationSerializer);

        // Setup basic service provider mocks
        var contextCreatorService = A.Fake<IContextCreatorService>();
        var nodeLookupService = A.Fake<INodeLookupService>();
        var logger = A.Fake<IPipelineLogger>();

        A.CallTo(() => _serviceProvider.GetService(typeof(IContextCreatorService))).Returns(contextCreatorService);
        A.CallTo(() => _serviceProvider.GetService(typeof(INodeLookupService))).Returns(nodeLookupService);
        A.CallTo(() => _serviceProvider.GetService(typeof(IPipelineLogger))).Returns(logger);
    }

    private PipelineConfigurationDto CreateTestPipelineConfiguration(string nodeConfiguration = "test-configuration")
    {
        return new PipelineConfigurationDto(OctoObjectId.GenerateNewId(),
            new RtEntityId("TestModel/TestType", OctoObjectId.GenerateNewId()),
            _faker.Random.Bool(), nodeConfiguration,
            new List<ConfigurationDto>());
    }

    private NodeDefinitionRoot CreateTestNodeDefinitionRoot(bool includeTriggers = true)
    {
        var triggerConfig = includeTriggers ? new[] { A.Fake<TriggerNodeConfiguration>() } : null;
        return new NodeDefinitionRoot { Triggers = triggerConfig };
    }

    [Fact]
    public async Task RegisterPipelineAsync_ValidConfiguration_Success()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        var nodeDefinitionRoot = CreateTestNodeDefinitionRoot();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(nodeDefinitionRoot);

        // Setup mocks for trigger node creation
        var triggerNode = A.Fake<ITriggerPipelineNode>();
        var nodeLookupService = A.Fake<INodeLookupService>();
        string? nodeQualifiedName = "TestTriggerNode";

        A.CallTo(() => _serviceProvider.GetService(typeof(INodeLookupService))).Returns(nodeLookupService);
        A.CallTo(() => nodeLookupService.TryGetNodeConfigurationQualifiedName(A<Type>._, out nodeQualifiedName))
            .Returns(true);
        A.CallTo(() => nodeLookupService.TryCreateInstance(_serviceProvider, nodeQualifiedName, out triggerNode))
            .Returns(true);

        var contextCreatorService = A.Fake<IContextCreatorService>();
        var triggerContext = A.Fake<ITriggerContext>();
        A.CallTo(() => _serviceProvider.GetService(typeof(IContextCreatorService))).Returns(contextCreatorService);
        A.CallTo(() => contextCreatorService.CreateTriggerContext(
                A<string>._, A<OctoObjectId>._, A<RtEntityId>._, A<INodeContext>._, A<IGlobalConfiguration>._))
            .Returns(triggerContext);

        // Act
        await _service.RegisterPipelineAsync(tenantId, pipelineConfig);

        // Assert
        Assert.True(_service.IsRegistered(tenantId, pipelineConfig.PipelineRtEntityId));
        Assert.True(_service.TryGetPipelineRegistration(tenantId, pipelineConfig.PipelineRtEntityId,
            out var registration));
        Assert.NotNull(registration);
        Assert.Equal(tenantId, registration.TenantId);
        Assert.Equal(pipelineConfig.DataFlowRtId, registration.DataFlowRtId);
        Assert.Equal(pipelineConfig.PipelineRtEntityId, registration.PipelineRtEntityId);
    }

    [Fact]
    public async Task RegisterPipelineAsync_NoTriggers_ThrowsException()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        var nodeDefinitionRoot = CreateTestNodeDefinitionRoot(includeTriggers: false);

        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(nodeDefinitionRoot);

        // Act & Assert
        var exception =
            await Assert.ThrowsAsync<PipelineExecutionException>(() =>
                _service.RegisterPipelineAsync(tenantId, pipelineConfig));

        Assert.Contains("trigger missing", exception.Message.ToLower());
    }

    [Fact]
    public async Task RegisterPipelinesAsync_AllValid_ReturnsTrue()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfigs = new[]
        {
            CreateTestPipelineConfiguration(),
            CreateTestPipelineConfiguration()
        };
        var errorMessages = new List<DeploymentUpdateErrorMessageDto>();
        var nodeDefinitionRoot = CreateTestNodeDefinitionRoot();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .Returns(nodeDefinitionRoot);

        // Setup mocks for trigger nodes
        SetupTriggerNodeMocks();

        // Act
        var result = await _service.RegisterPipelinesAsync(tenantId, pipelineConfigs, errorMessages);

        // Assert
        Assert.True(result);
        Assert.Empty(errorMessages);
        Assert.True(_service.IsRegistered(tenantId, pipelineConfigs[0].PipelineRtEntityId));
        Assert.True(_service.IsRegistered(tenantId, pipelineConfigs[1].PipelineRtEntityId));
    }

    [Fact]
    public async Task RegisterPipelinesAsync_OneInvalid_ReturnsFalseAndAddsError()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var validConfig = CreateTestPipelineConfiguration("{\"trigger\": []}");
        var invalidConfig = CreateTestPipelineConfiguration();
        var pipelineConfigs = new[] { validConfig, invalidConfig };
        var errorMessages = new List<DeploymentUpdateErrorMessageDto>();

        var validNodeDefinitionRoot = CreateTestNodeDefinitionRoot();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(validConfig.NodeConfiguration))
            .Returns(validNodeDefinitionRoot);
        A.CallTo(() => _configurationSerializer.DeserializeAsync(invalidConfig.NodeConfiguration))
            .Throws<PipelineSerializationException>();

        SetupTriggerNodeMocks();

        // Act
        var result = await _service.RegisterPipelinesAsync(tenantId, pipelineConfigs, errorMessages);

        // Assert
        Assert.False(result);
        Assert.Single(errorMessages);
        Assert.Equal(invalidConfig.PipelineRtEntityId, errorMessages[0].PipelineRtEntityId);
        Assert.Equal(invalidConfig.DataFlowRtId, errorMessages[0].DataFlowRtId);
        Assert.True(_service.IsRegistered(tenantId, validConfig.PipelineRtEntityId));
        Assert.False(_service.IsRegistered(tenantId, invalidConfig.PipelineRtEntityId));
    }

    [Fact]
    public async Task UnregisterPipelineAsync_ExistingPipeline_RemovesPipeline()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        var nodeDefinitionRoot = CreateTestNodeDefinitionRoot();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(nodeDefinitionRoot);

        SetupTriggerNodeMocks();

        // Register pipeline first
        await _service.RegisterPipelineAsync(tenantId, pipelineConfig);
        Assert.True(_service.IsRegistered(tenantId, pipelineConfig.PipelineRtEntityId));

        // Act
        await _service.UnregisterPipelineAsync(tenantId, pipelineConfig.PipelineRtEntityId);

        // Assert
        Assert.False(_service.IsRegistered(tenantId, pipelineConfig.PipelineRtEntityId));
        Assert.False(_service.TryGetPipelineRegistration(tenantId, pipelineConfig.PipelineRtEntityId, out _));
    }

    [Fact]
    public async Task UnregisterPipelineAsync_NonExistingPipeline_DoesNotThrow()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineRtEntityId = new RtEntityId("TestModel/TestType", OctoObjectId.GenerateNewId());

        // Act & Assert - Should not throw
        await _service.UnregisterPipelineAsync(tenantId, pipelineRtEntityId);
    }

    [Fact]
    public async Task UnregisterAllPipelinesAsync_MultiplePipelines_RemovesAll()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfigs = new[]
        {
            CreateTestPipelineConfiguration(),
            CreateTestPipelineConfiguration()
        };
        var nodeDefinitionRoot = CreateTestNodeDefinitionRoot();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .Returns(nodeDefinitionRoot);

        SetupTriggerNodeMocks();

        // Register pipelines
        foreach (var config in pipelineConfigs)
        {
            await _service.RegisterPipelineAsync(tenantId, config);
        }

        Assert.True(_service.IsRegistered(tenantId, pipelineConfigs[0].PipelineRtEntityId));
        Assert.True(_service.IsRegistered(tenantId, pipelineConfigs[1].PipelineRtEntityId));

        // Act
        await _service.UnregisterAllPipelinesAsync(tenantId);

        // Assert
        Assert.False(_service.IsRegistered(tenantId, pipelineConfigs[0].PipelineRtEntityId));
        Assert.False(_service.IsRegistered(tenantId, pipelineConfigs[1].PipelineRtEntityId));
    }

    [Fact]
    public async Task UnregisterAllPipelinesAsync_DifferentTenants_OnlyRemovesSpecificTenant()
    {
        // Arrange
        var tenantId1 = _faker.Random.Guid().ToString();
        var tenantId2 = _faker.Random.Guid().ToString();
        var pipelineConfig1 = CreateTestPipelineConfiguration();
        var pipelineConfig2 = CreateTestPipelineConfiguration();
        var nodeDefinitionRoot = CreateTestNodeDefinitionRoot();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .Returns(nodeDefinitionRoot);

        SetupTriggerNodeMocks();

        // Register pipelines for different tenants
        await _service.RegisterPipelineAsync(tenantId1, pipelineConfig1);
        await _service.RegisterPipelineAsync(tenantId2, pipelineConfig2);

        // Act
        await _service.UnregisterAllPipelinesAsync(tenantId1);

        // Assert
        Assert.False(_service.IsRegistered(tenantId1, pipelineConfig1.PipelineRtEntityId));
        Assert.True(_service.IsRegistered(tenantId2, pipelineConfig2.PipelineRtEntityId));
    }

    [Fact]
    public void IsRegistered_NonExistingPipeline_ReturnsFalse()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineRtEntityId = new RtEntityId("TestModel/TestType", OctoObjectId.GenerateNewId());

        // Act
        var result = _service.IsRegistered(tenantId, pipelineRtEntityId);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task TryGetPipelineRegistration_ExistingPipeline_ReturnsTrue()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        var nodeDefinitionRoot = CreateTestNodeDefinitionRoot();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(nodeDefinitionRoot);

        SetupTriggerNodeMocks();

        await _service.RegisterPipelineAsync(tenantId, pipelineConfig);

        // Act
        var result =
            _service.TryGetPipelineRegistration(tenantId, pipelineConfig.PipelineRtEntityId, out var registration);

        // Assert
        Assert.True(result);
        Assert.NotNull(registration);
        Assert.Equal(tenantId, registration.TenantId);
        Assert.Equal(pipelineConfig.PipelineRtEntityId, registration.PipelineRtEntityId);
    }

    [Fact]
    public void TryGetPipelineRegistration_NonExistingPipeline_ReturnsFalse()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineRtEntityId = new RtEntityId("TestModel/TestType", OctoObjectId.GenerateNewId());

        // Act
        var result = _service.TryGetPipelineRegistration(tenantId, pipelineRtEntityId, out var registration);

        // Assert
        Assert.False(result);
        Assert.Null(registration);
    }

    [Fact]
    public async Task RegisterPipelinesAsync_ClearsExistingRegistrations()
    {
        // Arrange
        var tenantId = _faker.Random.Guid().ToString();
        var firstConfig = CreateTestPipelineConfiguration();
        var secondConfig = CreateTestPipelineConfiguration();
        var nodeDefinitionRoot = CreateTestNodeDefinitionRoot();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .Returns(nodeDefinitionRoot);

        SetupTriggerNodeMocks();

        // Register first pipeline
        await _service.RegisterPipelineAsync(tenantId, firstConfig);
        Assert.True(_service.IsRegistered(tenantId, firstConfig.PipelineRtEntityId));

        // Act - Register a new set of pipelines
        var errorMessages = new List<DeploymentUpdateErrorMessageDto>();
        await _service.RegisterPipelinesAsync(tenantId, [secondConfig], errorMessages);

        // Assert
        Assert.False(_service.IsRegistered(tenantId, firstConfig.PipelineRtEntityId));
        Assert.True(_service.IsRegistered(tenantId, secondConfig.PipelineRtEntityId));
    }

    [Fact]
    public async Task RegisterPipelineAsync_ExistingRegistration_ReplacesStaleRegistrationAndStopsOldTriggers()
    {
        // AB#4559: a re-registration without prior unregister must replace the surviving
        // registration (old GlobalConfiguration) instead of silently keeping it while the DTO map
        // already holds the new configuration.
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineRtEntityId = new RtEntityId("TestModel/TestType", OctoObjectId.GenerateNewId());
        var dataFlowRtId = OctoObjectId.GenerateNewId();
        var configurationRtId = OctoObjectId.GenerateNewId();
        var oldConfig = new PipelineConfigurationDto(dataFlowRtId, pipelineRtEntityId, false, "test-configuration",
            [new ConfigurationDto(configurationRtId, new RtCkId<CkTypeId>("TestModel/TestConfig"), "ApiConfig", "\"old\"")]);
        var newConfig = new PipelineConfigurationDto(dataFlowRtId, pipelineRtEntityId, false, "test-configuration",
            [new ConfigurationDto(configurationRtId, new RtCkId<CkTypeId>("TestModel/TestConfig"), "ApiConfig", "\"new\"")]);

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();

        await _service.RegisterPipelineAsync(tenantId, oldConfig);

        // Act: register again without unregistering first (the stale-registration path)
        await _service.RegisterPipelineAsync(tenantId, newConfig);

        // Assert: the active registration serves the NEW configuration, the old triggers are stopped
        Assert.True(_service.TryGetPipelineRegistration(tenantId, pipelineRtEntityId, out var registration));
        Assert.Equal("\"new\"", registration!.GlobalConfiguration.GetRawJson("ApiConfig"));
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => triggerNode.StartAsync(A<ITriggerContext>._)).MustHaveHappenedTwiceExactly();

        // A further selective update with the identical configuration is correctly detected as
        // unchanged — no additional trigger start.
        var errorMessages = new List<DeploymentUpdateErrorMessageDto>();
        var success = await _service.UpdatePipelinesAsync(tenantId, [newConfig], errorMessages);
        Assert.True(success);
        Assert.Empty(errorMessages);
        A.CallTo(() => triggerNode.StartAsync(A<ITriggerContext>._)).MustHaveHappenedTwiceExactly();
    }

    [Fact]
    public async Task UpdatePipelinesAsync_ChangedConfiguration_MaterializesNewGlobalConfiguration()
    {
        // AB#4559 signature: after a config entity change, a redeploy must materialize the new
        // GlobalConfiguration for executions.
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineRtEntityId = new RtEntityId("TestModel/TestType", OctoObjectId.GenerateNewId());
        var dataFlowRtId = OctoObjectId.GenerateNewId();
        var configurationRtId = OctoObjectId.GenerateNewId();
        var oldConfig = new PipelineConfigurationDto(dataFlowRtId, pipelineRtEntityId, false, "test-configuration",
            [new ConfigurationDto(configurationRtId, new RtCkId<CkTypeId>("TestModel/TestConfig"), "ApiConfig", "\"old\"")]);
        var newConfig = new PipelineConfigurationDto(dataFlowRtId, pipelineRtEntityId, false, "test-configuration",
            [new ConfigurationDto(configurationRtId, new RtCkId<CkTypeId>("TestModel/TestConfig"), "ApiConfig", "\"new\"")]);

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();

        await _service.RegisterPipelineAsync(tenantId, oldConfig);

        // Act
        var errorMessages = new List<DeploymentUpdateErrorMessageDto>();
        var success = await _service.UpdatePipelinesAsync(tenantId, [newConfig], errorMessages);

        // Assert
        Assert.True(success);
        Assert.True(_service.TryGetPipelineRegistration(tenantId, pipelineRtEntityId, out var registration));
        Assert.Equal("\"new\"", registration!.GlobalConfiguration.GetRawJson("ApiConfig"));
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task RegisterPipelinesAsync_SurvivingRegistrations_StopsTheirTriggerNodes()
    {
        // AB#4559: the full re-registration must stop trigger nodes of surviving registrations
        // instead of clearing the dictionaries and leaking the running nodes.
        var tenantId = _faker.Random.Guid().ToString();
        var firstConfig = CreateTestPipelineConfiguration();
        var secondConfig = CreateTestPipelineConfiguration();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();

        await _service.RegisterPipelineAsync(tenantId, firstConfig);

        // Act
        var errorMessages = new List<DeploymentUpdateErrorMessageDto>();
        await _service.RegisterPipelinesAsync(tenantId, [secondConfig], errorMessages);

        // Assert: the first pipeline's trigger nodes were stopped, not leaked
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
        Assert.False(_service.IsRegistered(tenantId, firstConfig.PipelineRtEntityId));
        Assert.True(_service.IsRegistered(tenantId, secondConfig.PipelineRtEntityId));
    }

    [Fact]
    public async Task UpdatePipelinesAsync_RemovedPipelineTriggerStopThrows_DoesNotAbortBatch()
    {
        // AB#4761: a removed pipeline whose trigger StopAsync throws (e.g. a FromMicrosoftGraphEmail
        // node whose polling task faulted) must NOT abort the whole selective update. Before the
        // fix the throw propagated out of UpdatePipelinesAsync and flipped the adapter to
        // ConfigurationState=Error; now the update logs and continues, still registering the other
        // pipelines, and never throws.
        var tenantId = _faker.Random.Guid().ToString();
        var toRemoveConfig = CreateTestPipelineConfiguration();
        var newConfig = CreateTestPipelineConfiguration();

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._))
            .Throws(new InvalidOperationException("trigger stop boom"));

        // Register the pipeline that the update will drop (its unregister will throw).
        await _service.RegisterPipelineAsync(tenantId, toRemoveConfig);

        // Act: selective update that removes toRemoveConfig and adds newConfig.
        var errorMessages = new List<DeploymentUpdateErrorMessageDto>();
        var exception = await Record.ExceptionAsync(() =>
            _service.UpdatePipelinesAsync(tenantId, [newConfig], errorMessages));

        // Assert: the failing unregister did not abort the batch — no throw, the new pipeline is
        // registered, and the failing StopAsync was actually attempted.
        Assert.Null(exception);
        Assert.True(_service.IsRegistered(tenantId, newConfig.PipelineRtEntityId));
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).MustHaveHappened();
    }

    [Fact]
    public async Task UnregisterPipelineAsync_TriggerStopHangs_ReturnsBoundedAndLeavesRegistryUsable()
    {
        // AB#4968: a trigger stop that never completes (observed live: a MassTransit receive
        // endpoint stop on a bus that was never started) used to pin the unregister - and with it
        // the registry lock - forever. The stop is now bounded per node; the failure surfaces
        // through the existing failure collection and the registry stays usable.
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._))
            .ReturnsLazily(_ => new TaskCompletionSource().Task);

        await _service.RegisterPipelineAsync(tenantId, pipelineConfig);
        Assert.True(_service.TryGetPipelineRegistration(tenantId, pipelineConfig.PipelineRtEntityId,
            out var registration));
        registration!.TriggerStopTimeout = TimeSpan.FromMilliseconds(200);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            _service.UnregisterPipelineAsync(tenantId, pipelineConfig.PipelineRtEntityId));

        // The timeout is reported, the registration is gone regardless of the hanging stop, and
        // the registry lock is free again: the follow-up registration must succeed instead of
        // blocking forever.
        Assert.Contains(nameof(TimeoutException), ex.ToString());
        Assert.False(_service.IsRegistered(tenantId, pipelineConfig.PipelineRtEntityId));

        var secondConfig = CreateTestPipelineConfiguration("second-configuration");
        A.CallTo(() => _configurationSerializer.DeserializeAsync(secondConfig.NodeConfiguration))
            .Returns(CreateTestNodeDefinitionRoot());
        await _service.RegisterPipelineAsync(tenantId, secondConfig);
        Assert.True(_service.IsRegistered(tenantId, secondConfig.PipelineRtEntityId));
    }

    [Fact]
    public async Task RegistryLock_HeldByHangingUnregister_TimesOutLoudlyInsteadOfHangingForever()
    {
        // AB#4968: while an abandoned unregister holds the registry lock, every later registry
        // operation used to block silently with no log line - the adapter reported healthy and
        // Configured while serving nothing. The lock wait is now bounded and fails with a
        // descriptive exception.
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        var stopBlocked = new TaskCompletionSource();
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._))
            .ReturnsLazily(_ => stopBlocked.Task);

        await _service.RegisterPipelineAsync(tenantId, pipelineConfig);
        Assert.True(_service.TryGetPipelineRegistration(tenantId, pipelineConfig.PipelineRtEntityId,
            out var registration));
        registration!.TriggerStopTimeout = TimeSpan.FromSeconds(30);
        _service.RegistryLockTimeout = TimeSpan.FromMilliseconds(200);

        var hangingUnregister = _service.UnregisterPipelineAsync(tenantId, pipelineConfig.PipelineRtEntityId);

        // From here on the unregister is inside the hanging stop and holds the lock.
        await registration.TriggersStopping.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => _service.UnregisterAllPipelinesAsync(tenantId));
        Assert.Contains("pipeline registry lock", ex.Message);

        // Release the hanging stop so the first unregister completes cleanly.
        stopBlocked.SetResult();
        await hangingUnregister;
    }

    [Fact]
    public async Task PoolMember_RegisterPipelinesAsync_RegistersWithoutStartingTriggerNodes()
    {
        // AB#5863 / AB#5828: on a pool member the lease is the trigger. Starting a borrower's
        // FromPipelineTriggerEvent@1 declared and bound its durable trigger queue on a bus the
        // member never starts, and left it behind on release.
        A.CallTo(() => _serviceProvider.GetService(typeof(IAdapterTenantScope)))
            .Returns(new AdapterPoolTenantScope());
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        var errors = new List<DeploymentUpdateErrorMessageDto>();

        var result = await _service.RegisterPipelinesAsync(tenantId, [pipelineConfig], errors);

        // Registered - the work item resolves the registration to run it ...
        Assert.True(result);
        Assert.Empty(errors);
        Assert.True(_service.TryGetPipelineRegistration(tenantId, pipelineConfig.PipelineRtEntityId,
            out var registration));
        Assert.NotNull(registration);
        // ... but no trigger node was ever created, let alone started.
        A.CallTo(() => triggerNode.StartAsync(A<ITriggerContext>._)).MustNotHaveHappened();
        var nodeLookupService = (INodeLookupService)_serviceProvider.GetService(typeof(INodeLookupService))!;
        string? ignored;
        ITriggerPipelineNode? ignoredNode;
        A.CallTo(() => nodeLookupService.TryCreateInstance(A<IServiceProvider>._, A<string>._, out ignoredNode))
            .MustNotHaveHappened();
        A.CallTo(() => nodeLookupService.TryGetNodeConfigurationQualifiedName(A<Type>._, out ignored))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task PoolMember_UnregisterAllPipelinesAsync_ReturnsAtOnceEvenIfATriggerStopWouldHang()
    {
        // AB#5863: the stop of a FromPipelineTriggerEvent@1 endpoint on the member's unstarted bus
        // waits for a ready state that never comes (AB#4968 pattern). With the default 30 s
        // TriggerStopTimeout that failed every lease's release and drained the member. On a member
        // nothing was started, so the leave has nothing to stop.
        A.CallTo(() => _serviceProvider.GetService(typeof(IAdapterTenantScope)))
            .Returns(new AdapterPoolTenantScope());
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._))
            .ReturnsLazily(_ => new TaskCompletionSource().Task);
        await _service.RegisterPipelinesAsync(tenantId, [pipelineConfig], []);

        // Deterministic: the unregister has no time-based step left - it either completes
        // synchronously with the registry or is stuck. The 10 s guard only turns a regression into a
        // failure instead of a 30 s stall.
        await _service.UnregisterAllPipelinesAsync(tenantId)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(_service.IsRegistered(tenantId, pipelineConfig.PipelineRtEntityId));
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task DedicatedAdapter_RegisterPipelineAsync_StillStartsTriggerNodes()
    {
        // The other side of AB#5863: a dedicated adapter's triggers are its only source of work.
        A.CallTo(() => _serviceProvider.GetService(typeof(IAdapterTenantScope)))
            .Returns(new AdapterTenantScope());
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(pipelineConfig.NodeConfiguration))
            .Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();

        await _service.RegisterPipelineAsync(tenantId, pipelineConfig);

        A.CallTo(() => triggerNode.StartAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();

        await _service.UnregisterPipelineAsync(tenantId, pipelineConfig.PipelineRtEntityId);
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).MustHaveHappenedOnceExactly();
    }

    // AB#11771: BufferData decides whether key-less legacy chunks have exactly one owner from a registry snapshot.
    // That snapshot must not be taken while the registry is only partly filled.

    [Fact]
    public async Task TryGetSettledPipelineRegistrations_RightAfterARegistration_IsNotSettledUntilTheSettlePeriodPassed()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero));
        A.CallTo(() => _serviceProvider.GetService(typeof(TimeProvider))).Returns(time);
        var tenantId = _faker.Random.Guid().ToString();
        var pipelineConfig = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._)).Returns(CreateTestNodeDefinitionRoot());
        SetupTriggerNodeMocks();

        await _service.RegisterPipelinesAsync(tenantId, [pipelineConfig], []);

        Assert.False(_service.TryGetSettledPipelineRegistrations(TimeSpan.FromMinutes(2), out var none,
            out var reason));
        Assert.Null(none);
        Assert.Contains("changed", reason);

        time.Now += TimeSpan.FromMinutes(2);

        Assert.True(_service.TryGetSettledPipelineRegistrations(TimeSpan.FromMinutes(2), out var registrations,
            out _));
        Assert.Equal(pipelineConfig.PipelineRtEntityId, Assert.Single(registrations).PipelineRtEntityId);
    }

    [Fact]
    public async Task TryGetSettledPipelineRegistrations_WhileABatchRegistersPipelineByPipeline_IsNotSettled()
    {
        var tenantId = _faker.Random.Guid().ToString();
        var first = CreateTestPipelineConfiguration("first");
        var second = CreateTestPipelineConfiguration("second");
        var secondDeserializing = new TaskCompletionSource();
        var releaseSecond = new TaskCompletionSource<NodeDefinitionRoot>();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(first.NodeConfiguration))
            .Returns(CreateTestNodeDefinitionRoot());
        A.CallTo(() => _configurationSerializer.DeserializeAsync(second.NodeConfiguration))
            .ReturnsLazily(_ =>
            {
                secondDeserializing.TrySetResult();
                return releaseSecond.Task;
            });
        SetupTriggerNodeMocks();

        var batch = _service.RegisterPipelinesAsync(tenantId, [first, second], []);
        await secondDeserializing.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // only the first pipeline is registered so far: a snapshot now would show one pipeline where there are two
        Assert.True(_service.IsRegistered(tenantId, first.PipelineRtEntityId));
        Assert.False(_service.TryGetSettledPipelineRegistrations(TimeSpan.Zero, out _, out var reason));
        Assert.Contains("running", reason);

        releaseSecond.SetResult(CreateTestNodeDefinitionRoot());
        Assert.True(await batch);

        Assert.True(_service.TryGetSettledPipelineRegistrations(TimeSpan.Zero, out var registrations, out _));
        Assert.Equal(2, registrations.Count);
    }

    [Fact]
    public async Task TryGetSettledPipelineRegistrations_AfterAFailedRegistration_IsNotSettledUntilItIsNoLongerConfigured()
    {
        var tenantId = _faker.Random.Guid().ToString();
        var valid = CreateTestPipelineConfiguration("valid");
        var invalid = CreateTestPipelineConfiguration("invalid");
        A.CallTo(() => _configurationSerializer.DeserializeAsync(valid.NodeConfiguration))
            .Returns(CreateTestNodeDefinitionRoot());
        A.CallTo(() => _configurationSerializer.DeserializeAsync(invalid.NodeConfiguration))
            .Throws<PipelineSerializationException>();
        SetupTriggerNodeMocks();

        Assert.False(await _service.RegisterPipelinesAsync(tenantId, [valid, invalid], []));

        // the failed pipeline exists in the configuration but not in the registry
        Assert.False(_service.TryGetSettledPipelineRegistrations(TimeSpan.Zero, out _, out var reason));
        Assert.Contains("failed", reason);

        Assert.True(await _service.UpdatePipelinesAsync(tenantId, [valid], []));

        Assert.True(_service.TryGetSettledPipelineRegistrations(TimeSpan.Zero, out var registrations, out _));
        Assert.Equal(valid.PipelineRtEntityId, Assert.Single(registrations).PipelineRtEntityId);
    }

    [Fact]
    public async Task UpdatePipelinesAsync_SeveralPipelines_IsUpdatingUntilTheLastOneIsBack()
    {
        // AB#11359: a waiting start asks for this to tell a pipeline that comes back from one that is gone.
        var tenantId = _faker.Random.Guid().ToString();
        PipelineConfigurationDto[] old = [CreateTestPipelineConfiguration("old"), CreateTestPipelineConfiguration("old")];
        var changed = old.Select(c => new PipelineConfigurationDto(c.DataFlowRtId, c.PipelineRtEntityId,
            c.IsDebuggingEnabled, "new", new List<ConfigurationDto>())).ToList();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._)).Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        Assert.True(await _service.RegisterPipelinesAsync(tenantId, old, []));
        Assert.False(_service.IsUpdating);
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).ReturnsLazily(_ =>
        {
            stopEntered.TrySetResult();
            return releaseStop.Task;
        });

        var update = _service.UpdatePipelinesAsync(tenantId, changed, []);
        await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(_service.IsUpdating);

        releaseStop.SetResult();
        Assert.True(await update);
        Assert.False(_service.IsUpdating);
        Assert.All(old, c => Assert.True(_service.IsRegistered(tenantId, c.PipelineRtEntityId)));
    }

    /// <summary>
    /// AB#11359: the first of two changed pipelines still stops, so both are registered with their old definition.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryGetRegistrationForStart_DuringAnUpdate_OnlyForPipelinesItLeavesAsTheyAre(bool isChangeNotRemoval)
    {
        var tenantId = _faker.Random.Guid().ToString();
        var unchanged = CreateTestPipelineConfiguration("old");
        PipelineConfigurationDto[] old = [CreateTestPipelineConfiguration("old"), CreateTestPipelineConfiguration("old")];
        List<PipelineConfigurationDto> target = [unchanged];
        if (isChangeNotRemoval)
        {
            target.AddRange(old.Select(c => new PipelineConfigurationDto(c.DataFlowRtId, c.PipelineRtEntityId,
                c.IsDebuggingEnabled, "new", new List<ConfigurationDto>())));
        }

        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .ReturnsLazily(() => CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        Assert.True(await _service.RegisterPipelinesAsync(tenantId, [unchanged, .. old], []));
        var before = old.Select(c => ForStart(tenantId, c)).ToArray();
        Assert.All(before, Assert.NotNull);
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).ReturnsLazily(_ =>
        {
            stopEntered.TrySetResult();
            return releaseStop.Task;
        });

        var update = _service.UpdatePipelinesAsync(tenantId, target, []);
        await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.All(old, c => Assert.True(_service.IsRegistered(tenantId, c.PipelineRtEntityId)));
        Assert.All(old, c => Assert.Null(ForStart(tenantId, c)));
        Assert.NotNull(ForStart(tenantId, unchanged));

        releaseStop.SetResult();
        Assert.True(await update);
        var after = old.Select(c => ForStart(tenantId, c)).ToArray();
        Assert.All(after.Zip(before), p => Assert.NotSame(p.Second, p.First));
        Assert.All(after, r => Assert.Equal(isChangeNotRemoval, r != null));
    }

    /// <summary>
    /// AB#11890: only until its triggers have stopped, also when the stop fails.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnregisterPipelineAsync_IsRegisteredUntilItsTriggersHaveStopped(bool stopFails)
    {
        var tenantId = _faker.Random.Guid().ToString();
        var pipeline = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._)).Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        await _service.RegisterPipelineAsync(tenantId, pipeline);
        var wasRegistered = false;
        A.CallTo(() => triggerNode.StopAsync(A<ITriggerContext>._)).ReturnsLazily(_ =>
        {
            wasRegistered = _service.IsRegistered(tenantId, pipeline.PipelineRtEntityId);
            return stopFails ? Task.FromException(new InvalidOperationException("broken")) : Task.CompletedTask;
        });

        var failure = await Record.ExceptionAsync(() =>
            _service.UnregisterPipelineAsync(tenantId, pipeline.PipelineRtEntityId));

        Assert.Equal(stopFails, failure != null);
        Assert.True(wasRegistered);
        Assert.False(_service.IsRegistered(tenantId, pipeline.PipelineRtEntityId));
    }

    [Fact]
    public async Task RegisterPipelineAsync_TriggerDoesNotStart_IsNotRegistered()
    {
        var tenantId = _faker.Random.Guid().ToString();
        var pipeline = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._)).Returns(CreateTestNodeDefinitionRoot());
        var triggerNode = SetupTriggerNodeMocks();
        A.CallTo(() => triggerNode.StartAsync(A<ITriggerContext>._)).ThrowsAsync(new InvalidOperationException("broken"));

        await Assert.ThrowsAnyAsync<Exception>(() => _service.RegisterPipelineAsync(tenantId, pipeline));

        Assert.False(_service.IsRegistered(tenantId, pipeline.PipelineRtEntityId));
    }

    [Fact]
    public async Task TryGetRegistrationForStart_WhileAnUpdateIsAnnounced_IsFalse()
    {
        var tenantId = _faker.Random.Guid().ToString();
        var pipeline = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._)).Returns(CreateTestNodeDefinitionRoot());
        SetupTriggerNodeMocks();
        await _service.RegisterPipelineAsync(tenantId, pipeline);

        using (_service.BeginUpdate())
        {
            Assert.Null(ForStart(tenantId, pipeline));
        }

        Assert.NotNull(ForStart(tenantId, pipeline));
    }

    [Fact]
    public async Task TryGetRegistrationForStart_AfterAnUpdateThatFailed_IsNotBlocked()
    {
        var tenantId = _faker.Random.Guid().ToString();
        var pipeline = CreateTestPipelineConfiguration();
        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._)).Returns(CreateTestNodeDefinitionRoot());
        SetupTriggerNodeMocks();
        await _service.RegisterPipelineAsync(tenantId, pipeline);
        A.CallTo(() => _configurationSerializer.DeserializeAsync(A<string>._))
            .ThrowsAsync(new InvalidOperationException("broken definition"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.RegisterPipelineAsync(tenantId, pipeline));

        Assert.NotNull(ForStart(tenantId, pipeline));
    }

    private PipelineRegistration? ForStart(string tenantId, PipelineConfigurationDto pipeline)
    {
        return _service.TryGetRegistrationForStart(tenantId, pipeline.PipelineRtEntityId, out var registration)
            ? registration
            : null;
    }

    [Fact]
    public void BeginUpdate_IsUpdatingUntilTheLastAnnouncementEnds()
    {
        var first = _service.BeginUpdate();
        var second = _service.BeginUpdate();

        first.Dispose();
        first.Dispose();
        Assert.True(_service.IsUpdating);

        second.Dispose();
        Assert.False(_service.IsUpdating);
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private ITriggerPipelineNode SetupTriggerNodeMocks()
    {
        var triggerNode = A.Fake<ITriggerPipelineNode>();
        var nodeLookupService = A.Fake<INodeLookupService>();
        string? nodeQualifiedName = "TestTriggerNode";

        A.CallTo(() => _serviceProvider.GetService(typeof(INodeLookupService))).Returns(nodeLookupService);
        A.CallTo(() => nodeLookupService.TryGetNodeConfigurationQualifiedName(A<Type>._, out nodeQualifiedName))
            .Returns(true);
        A.CallTo(() => nodeLookupService.TryCreateInstance(_serviceProvider, nodeQualifiedName, out triggerNode))
            .Returns(true);

        var contextCreatorService = A.Fake<IContextCreatorService>();
        var triggerContext = A.Fake<ITriggerContext>();
        A.CallTo(() => _serviceProvider.GetService(typeof(IContextCreatorService))).Returns(contextCreatorService);
        A.CallTo(() => contextCreatorService.CreateTriggerContext(
                A<string>._, A<OctoObjectId>._, A<RtEntityId>._, A<INodeContext>._, A<IGlobalConfiguration>._))
            .Returns(triggerContext);

        return triggerNode;
    }
}