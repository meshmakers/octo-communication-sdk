using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.Adapters;

/// <summary>
///     The offline start: an adapter with <see cref="AdapterOptions.OfflineStartEnabled" /> starts its pipelines from the
///     configuration it stored after its last registration while the communication controller, the identity service or
///     the name service cannot be reached. With the switch off nothing of it is registered.
/// </summary>
public class AdapterOfflineStartTests
{
    private const string TenantId = "testTenant";
    private const string AdapterCkTypeId = "System.Communication/Adapter";

    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    private static AdapterOptions Options(string? filePath = null, string? adapterRtId = null) =>
        new()
        {
            DedicatedTenantId = TenantId,
            AdapterRtId = adapterRtId ?? OctoObjectId.GenerateNewId().ToString(),
            AdapterCkTypeId = AdapterCkTypeId,
            CommunicationControllerServicesUri = "https://localhost:5015",
            OfflineStartEnabled = filePath != null,
            OfflineConfigurationFilePath = filePath,
            OfflineConfigurationKeyFilePath = filePath == null ? null : filePath + ".key"
        };

    private static AdapterConfigurationDto Configuration(int pipelineCount = 1) =>
        new(new RtEntityId(AdapterCkTypeId, OctoObjectId.GenerateNewId()), null,
            Enumerable.Range(0, pipelineCount).Select(_ => new PipelineConfigurationDto(OctoObjectId.GenerateNewId(),
                new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()), false,
                "transformations: []", new List<ConfigurationDto>())).ToList());

    private static IAdapterConfigurationStore StoreWith(AdapterConfigurationDto? configuration)
    {
        var store = A.Fake<IAdapterConfigurationStore>();
        A.CallTo(() => store.LoadAsync(A<CancellationToken>._)).Returns(configuration);
        return store;
    }

    // ---- Configuration store ----

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "offline-start-" + Guid.NewGuid().ToString("N"));

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }

    /// <summary>Creates the key file of the options with 32 random bytes unless it exists.</summary>
    private static byte[] EnsureKey(AdapterOptions options)
    {
        var keyFilePath = options.OfflineConfigurationKeyFilePath!;
        if (File.Exists(keyFilePath))
        {
            return File.ReadAllBytes(keyFilePath);
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(keyFilePath)!);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(FileAdapterConfigurationStore.KeyLength);
        File.WriteAllBytes(keyFilePath, key);
        return key;
    }

    private static FileAdapterConfigurationStore FileStore(AdapterOptions options,
        ILogger<FileAdapterConfigurationStore>? logger = null)
    {
        EnsureKey(options);
        return new FileAdapterConfigurationStore(Microsoft.Extensions.Options.Options.Create(options),
            logger ?? NullLogger<FileAdapterConfigurationStore>.Instance);
    }

    [Fact]
    public async Task Store_ASavedConfigurationIsLoadedAgainByANewProcess()
    {
        using var directory = new TemporaryDirectory();
        var options = Options(directory.File("sub/configuration.json"));
        var configuration = Configuration(2);

        await FileStore(options).SaveAsync(configuration, TestContext.Current.CancellationToken);
        var loaded = await FileStore(options).LoadAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(configuration.Pipelines.Select(p => p.PipelineRtEntityId),
            loaded.Pipelines.Select(p => p.PipelineRtEntityId));
    }

    [Fact]
    public async Task Store_AMissingFileGivesNoConfiguration()
    {
        using var directory = new TemporaryDirectory();

        var loaded = await FileStore(Options(directory.File("configuration.json")))
            .LoadAsync(TestContext.Current.CancellationToken);

        Assert.Null(loaded);
    }

    [Fact]
    public async Task Store_TheConfigurationOfAnotherAdapterIsNotUsed()
    {
        using var directory = new TemporaryDirectory();
        var filePath = directory.File("configuration.json");
        await FileStore(Options(filePath)).SaveAsync(Configuration(), TestContext.Current.CancellationToken);

        var loaded = await FileStore(Options(filePath)).LoadAsync(TestContext.Current.CancellationToken);

        Assert.Null(loaded);
    }

    [Fact]
    public async Task Store_ACorruptFileIsNotUsedAndItsContentIsNotLogged()
    {
        using var directory = new TemporaryDirectory();
        var filePath = directory.File("configuration.json");
        Directory.CreateDirectory(directory.Path);
        await File.WriteAllTextAsync(filePath, "{\"formatVersion\":1,\"configuration\":{\"secret-value\"",
            TestContext.Current.CancellationToken);
        var logger = new RecordingLogger<FileAdapterConfigurationStore>();

        var loaded = await FileStore(Options(filePath), logger).LoadAsync(TestContext.Current.CancellationToken);

        Assert.Null(loaded);
        Assert.Single(logger.Warnings);
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("secret-value", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Store_AFileOfANewerFormatIsNotUsed()
    {
        using var directory = new TemporaryDirectory();
        var filePath = directory.File("configuration.json");
        Directory.CreateDirectory(directory.Path);
        await File.WriteAllTextAsync(filePath, $"{{\"formatVersion\":{FileAdapterConfigurationStore.FormatVersion + 1}}}",
            TestContext.Current.CancellationToken);

        Assert.Null(await FileStore(Options(filePath)).LoadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Store_AFailedWriteKeepsTheConfigurationStoredBefore()
    {
        using var directory = new TemporaryDirectory();
        var options = Options(directory.File("configuration.json"));
        var before = Configuration(1);
        await FileStore(options).SaveAsync(before, TestContext.Current.CancellationToken);
        var store = FileStore(options);
        store.BeforeReplace = () => throw new IOException("disk full");

        await Assert.ThrowsAsync<IOException>(() =>
            store.SaveAsync(Configuration(3), TestContext.Current.CancellationToken));

        var loaded = await FileStore(options).LoadAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(loaded);
        Assert.Equal(before.Pipelines.First().PipelineRtEntityId, Assert.Single(loaded.Pipelines).PipelineRtEntityId);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Store_TheFileIsReadableAndWritableByItsOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes only");
        }

        using var directory = new TemporaryDirectory();
        var filePath = directory.File("configuration.json");

        await FileStore(Options(filePath)).SaveAsync(Configuration(), TestContext.Current.CancellationToken);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(filePath));
    }

    // ---- Service registration: what the switch changes ----

    [Fact]
    public void SwitchOff_RegistersTheDirectReporterAndNoStore()
    {
        var services = new ServiceCollection();

        services.AddAdapterConfigurationStore(Options(), isPoolMember: false);
        services.AddAdapterExecutionReporter(Options());

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IAdapterConfigurationStore));
        var reporter = Assert.Single(services, d => d.ServiceType == typeof(IPipelineExecutionReporter));
        Assert.Equal(typeof(AdapterPipelineExecutionReporter), reporter.ImplementationType);
    }

    [Fact]
    public void SwitchOn_RegistersTheStoreAndTheBackgroundReporter()
    {
        var options = Options("/var/lib/adapter/configuration.json");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        services.AddSingleton(A.Fake<IAdapterHubClient>());

        services.AddAdapterConfigurationStore(options, isPoolMember: false);
        services.AddAdapterExecutionReporter(options);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<FileAdapterConfigurationStore>(provider.GetRequiredService<IAdapterConfigurationStore>());
        Assert.IsType<BackgroundPipelineExecutionReporter>(provider.GetRequiredService<IPipelineExecutionReporter>());
    }

    [Fact]
    public void SwitchOn_WithoutAFilePath_RefusesToStart()
    {
        var options = Options();
        options.OfflineStartEnabled = true;

        var exception = Assert.Throws<AdapterException>(() =>
            new ServiceCollection().AddAdapterConfigurationStore(options, isPoolMember: false));

        Assert.Contains("OfflineConfigurationFilePath", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SwitchOn_OnAPoolMember_IsIgnored()
    {
        var services = new ServiceCollection();

        services.AddAdapterConfigurationStore(Options("/var/lib/adapter/configuration.json"), isPoolMember: true);

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IAdapterConfigurationStore));
    }

    // ---- Background reporter ----

    [Fact]
    public async Task BackgroundReporter_ARunDoesNotWaitForAHubThatHangs()
    {
        var inner = A.Fake<IPipelineExecutionReporter>();
        var hang = new TaskCompletionSource();
        A.CallTo(() => inner.ReportExecutionStartAsync(A<RtEntityId>._, A<Guid>._, A<PipelineTriggerType>._,
            A<DateTime>._, A<string?>._)).Returns(hang.Task);
        using var reporter = new BackgroundPipelineExecutionReporter(inner,
            NullLogger<BackgroundPipelineExecutionReporter>.Instance);

        var start = reporter.ReportExecutionStartAsync(new RtEntityId("System.Communication/Pipeline",
            OctoObjectId.GenerateNewId()), Guid.NewGuid(), PipelineTriggerType.Event, DateTime.UtcNow);
        var end = reporter.ReportExecutionEndAsync(Guid.NewGuid(), PipelineExecutionStatus.Completed,
            DateTime.UtcNow, 1);

        Assert.True(start.IsCompleted);
        Assert.True(end.IsCompleted);
        hang.SetResult();
        await reporter.DrainAsync(Generous);
    }

    [Fact]
    public async Task BackgroundReporter_SendsInTheOrderTheReportsWereMade()
    {
        var sent = new List<string>();
        var inner = A.Fake<IPipelineExecutionReporter>();
        A.CallTo(() => inner.ReportPipelineStatusAsync(A<RtEntityId>._, A<string>._!, A<bool>._, A<DateTime>._))
            .Invokes((RtEntityId _, string? message, bool _, DateTime _) =>
            {
                lock (sent)
                {
                    sent.Add(message!);
                }
            });
        using var reporter = new BackgroundPipelineExecutionReporter(inner,
            NullLogger<BackgroundPipelineExecutionReporter>.Instance);
        var pipeline = new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());

        for (var i = 0; i < 50; i++)
        {
            await reporter.ReportPipelineStatusAsync(pipeline, i.ToString(), false, DateTime.UtcNow);
        }

        await reporter.DrainAsync(Generous);
        Assert.Equal(Enumerable.Range(0, 50).Select(i => i.ToString()), sent);
    }

    [Fact]
    public async Task BackgroundReporter_AFullQueueGivesUpAStatusLineBeforeAnEndReport()
    {
        var sent = new List<string>();
        var inner = A.Fake<IPipelineExecutionReporter>();
        var hang = new TaskCompletionSource();
        A.CallTo(() => inner.ReportExecutionStartAsync(A<RtEntityId>._, A<Guid>._, A<PipelineTriggerType>._,
            A<DateTime>._, A<string?>._)).ReturnsLazily(() =>
        {
            lock (sent) { sent.Add("start"); }
            return hang.Task;
        });
        A.CallTo(() => inner.ReportPipelineStatusAsync(A<RtEntityId>._, A<string>._!, A<bool>._, A<DateTime>._))
            .Invokes(() => { lock (sent) { sent.Add("status"); } });
        A.CallTo(() => inner.ReportExecutionEndAsync(A<Guid>._, A<PipelineExecutionStatus>._, A<DateTime>._, A<int>._,
                A<string?>._, A<string?>._, A<PipelineExecutionFailureKind?>._))
            .Invokes(() => { lock (sent) { sent.Add("end"); } });
        using var reporter = new BackgroundPipelineExecutionReporter(inner,
            NullLogger<BackgroundPipelineExecutionReporter>.Instance, capacity: 2);
        var pipeline = new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());

        // The start report is taken out of the queue and hangs; the next two fill the queue.
        await reporter.ReportExecutionStartAsync(pipeline, Guid.NewGuid(), PipelineTriggerType.Event, DateTime.UtcNow);
        await WaitUntilAsync(() => { lock (sent) { return sent.Count == 1; } });
        await reporter.ReportPipelineStatusAsync(pipeline, "status", false, DateTime.UtcNow);
        await reporter.ReportExecutionEndAsync(Guid.NewGuid(), PipelineExecutionStatus.Completed, DateTime.UtcNow, 1);
        await reporter.ReportExecutionEndAsync(Guid.NewGuid(), PipelineExecutionStatus.Completed, DateTime.UtcNow, 1);

        hang.SetResult();
        await reporter.DrainAsync(Generous);

        Assert.Equal(["start", "end", "end"], sent);
        Assert.Equal(1, reporter.DroppedCount);
    }

    // ---- Outgoing login (decision 1) ----

    private static AdapterAccessTokenService TokenService(IAuthenticatorClient authenticatorClient,
        IServiceClientAccessToken accessToken, IAdapterConfigurationStore? store) =>
        new(NullLogger<AdapterAccessTokenService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new AdapterOptions
            {
                DedicatedTenantId = TenantId,
                IssuerUri = "https://identity.invalid",
                ClientId = "adapter",
                ClientSecret = "not-a-real-secret"
            }), accessToken, authenticatorClient, store)
        {
            RetryIntervalOverride = TimeSpan.FromMilliseconds(20)
        };

    [Fact]
    public async Task Login_WithAStoredConfiguration_AnUnreachableIdentityDoesNotBlockTheStart()
    {
        var authenticatorClient = A.Fake<IAuthenticatorClient>();
        var identity = new TaskCompletionSource<AuthenticationData>();
        A.CallTo(() => authenticatorClient.RequestClientCredentialsTokenAsync(
                A<ApiScopes>._, A<DefaultScopes>._, A<IEnumerable<string>?>._, A<string?>._, A<string?>._))
            .Returns(identity.Task);
        var accessToken = new ServiceClientAccessToken();
        using var service = TokenService(authenticatorClient, accessToken, StoreWith(Configuration()));

        // Hosted services start one after the other: a start that waits here holds back the pipelines.
        await service.StartAsync(CancellationToken.None).WaitAsync(Generous, TestContext.Current.CancellationToken);
        Assert.Null(accessToken.AccessToken);

        // The identity service answers later: the token is taken in the background.
        identity.SetResult(new AuthenticationData
            { AccessToken = "late-token", ExpiresAt = DateTime.Now + TimeSpan.FromHours(1) });
        await WaitUntilAsync(() => accessToken.AccessToken == "late-token");

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Login_WithoutAStoredConfiguration_TheStartStillWaitsForTheToken()
    {
        var authenticatorClient = A.Fake<IAuthenticatorClient>();
        A.CallTo(() => authenticatorClient.RequestClientCredentialsTokenAsync(
                A<ApiScopes>._, A<DefaultScopes>._, A<IEnumerable<string>?>._, A<string?>._, A<string?>._))
            .Returns(new AuthenticationData
                { AccessToken = "first-token", ExpiresAt = DateTime.Now + TimeSpan.FromHours(1) });
        var accessToken = new ServiceClientAccessToken();
        using var service = TokenService(authenticatorClient, accessToken, StoreWith(null));

        await service.StartAsync(CancellationToken.None);

        // As without the switch: the first registration needs the token, and nothing can run before it.
        Assert.Equal("first-token", accessToken.AccessToken);
        await service.StopAsync(CancellationToken.None);
    }

    // ---- Name check (decision 2) ----

    private static (DatastoreHostPreflight Preflight, Func<int> Calls) Preflight(IAdapterConfigurationStore? store,
        ILogger<DatastoreHostPreflight>? logger = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Adapter:BrokerHost"] = "broker.invalid" })
            .Build();
        var calls = 0;
        var preflight = new DatastoreHostPreflight(configuration,
            logger ?? NullLogger<DatastoreHostPreflight>.Instance, store)
        {
            Attempts = 3,
            RetryDelay = TimeSpan.Zero,
            ResolveAsync = (host, _) =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException($"no such host: {host}");
            }
        };
        return (preflight, () => Volatile.Read(ref calls));
    }

    [Fact]
    public async Task NameCheck_SwitchOnWithAStoredConfiguration_TriesOnceAndOnlyWarns()
    {
        var logger = new RecordingLogger<DatastoreHostPreflight>();
        var (preflight, calls) = Preflight(StoreWith(Configuration()), logger);

        await preflight.StartAsync(TestContext.Current.CancellationToken);
        await preflight.BackgroundCheck.WaitAsync(Generous, TestContext.Current.CancellationToken);

        Assert.Equal(1, calls());
        Assert.Contains(logger.Warnings, w => w.Contains("broker.invalid", StringComparison.Ordinal)
                                              && w.Contains("stored configuration", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NameCheck_SwitchOnWithoutAStoredConfiguration_TriesOnceAndRefusesTheStart()
    {
        var (preflight, calls) = Preflight(StoreWith(null));

        await Assert.ThrowsAsync<AdapterException>(() => preflight.StartAsync(TestContext.Current.CancellationToken));

        Assert.Equal(1, calls());
    }

    [Fact]
    public async Task NameCheck_SwitchOff_TriesEveryAttemptAsBefore()
    {
        var (preflight, calls) = Preflight(null);

        await Assert.ThrowsAsync<AdapterException>(() => preflight.StartAsync(TestContext.Current.CancellationToken));

        Assert.Equal(3, calls());
    }

    private sealed class KeyRecordingConfiguration(IConfiguration inner) : IConfiguration
    {
        public List<string> ReadKeys { get; } = [];

        public string? this[string key]
        {
            get
            {
                lock (ReadKeys)
                {
                    ReadKeys.Add(key);
                }

                return inner[key];
            }
            set => inner[key] = value;
        }

        public IConfigurationSection GetSection(string key)
        {
            lock (ReadKeys)
            {
                ReadKeys.Add(key);
            }

            return inner.GetSection(key);
        }

        public IEnumerable<IConfigurationSection> GetChildren() => inner.GetChildren();

        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => inner.GetReloadToken();
    }

    private static (DatastoreHostPreflight Preflight, KeyRecordingConfiguration Configuration, List<string> Resolved)
        CentralHostsPreflight(IAdapterConfigurationStore? store)
    {
        var configuration = new KeyRecordingConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["System:DatabaseHost"] = "central-db.invalid:27017",
                ["StreamData:Enabled"] = "true",
                ["Adapter:StreamDataHost"] = "central-stream.invalid",
                ["Adapter:BrokerHost"] = "broker.example"
            })
            .Build());
        var resolved = new List<string>();
        var preflight = new DatastoreHostPreflight(configuration, NullLogger<DatastoreHostPreflight>.Instance, store)
        {
            Attempts = 1,
            RetryDelay = TimeSpan.Zero,
            ResolveAsync = (host, _) =>
            {
                lock (resolved)
                {
                    resolved.Add(host);
                }

                return host.EndsWith(".invalid", StringComparison.Ordinal)
                    ? throw new InvalidOperationException($"no such host: {host}")
                    : Task.CompletedTask;
            }
        };
        return (preflight, configuration, resolved);
    }

    [Fact]
    public async Task NameCheck_EdgeMode_NeitherReadsNorChecksTheCentralDatabaseHosts()
    {
        var (preflight, configuration, resolved) = CentralHostsPreflight(StoreWith(null));

        await preflight.StartAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain("System:DatabaseHost", configuration.ReadKeys);
        Assert.DoesNotContain("Adapter:StreamDataHost", configuration.ReadKeys);
        Assert.Equal(["broker.example"], resolved);
    }

    [Fact]
    public async Task NameCheck_SwitchOff_StillChecksTheDatabaseHost()
    {
        var (preflight, configuration, resolved) = CentralHostsPreflight(null);

        var exception =
            await Assert.ThrowsAsync<AdapterException>(() => preflight.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("System:DatabaseHost", configuration.ReadKeys);
        Assert.Contains("central-db.invalid", resolved);
        Assert.Contains("System:DatabaseHost", exception.Message);
    }

    // ---- Start from the stored configuration and the later registration ----

    private sealed class ExecutionHarness
    {
        public IAdapterHubClient HubClient { get; } = A.Fake<IAdapterHubClient>();
        public IAdapterService AdapterService { get; } = A.Fake<IAdapterService>();
        public IPipelineRegistryService Registry { get; } = A.Fake<IPipelineRegistryService>();
        public IPipelineExecutionReporter Reporter { get; } = A.Fake<IPipelineExecutionReporter>();
        public AdapterExecutionService Service { get; }
        public Func<bool, Task>? Connect { get; private set; }

        public ExecutionHarness(IAdapterConfigurationStore? store)
        {
            A.CallTo(() => HubClient.IsAlive).Returns(true);
            // The centre is away: the hub client keeps trying and the start does not get past it.
            A.CallTo(() => HubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
                .Invokes((Func<bool, Task> connect, CancellationToken _) => Connect = connect)
                .Returns(Task.CompletedTask);
            A.CallTo(() => AdapterService.StartupAsync(A<AdapterStartup>._,
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._)).Returns(true);
            A.CallTo(() => Registry.UpdatePipelinesAsync(A<string>._, A<ICollection<PipelineConfigurationDto>>._,
                A<List<DeploymentUpdateErrorMessageDto>>._)).Returns(true);
            A.CallTo(() => Reporter.GetInterruptedExecutionIdsAsync())
                .Returns(Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()));

            Service = new AdapterExecutionService(HubClient, Microsoft.Extensions.Options.Options.Create(Options()),
                AdapterService, A.Fake<IAdapterHubCallbackService>(),
                new AdapterLifetimeManagement(A.Fake<IHostApplicationLifetime>()), Registry, Reporter,
                configurationStore: store)
            {
                RegistrationRetryBaseDelay = TimeSpan.FromMilliseconds(1)
            };
        }

        public void ControllerReturns(AdapterConfigurationDto configuration) =>
            A.CallTo(() => HubClient.RegisterAdapterAsync(A<RtEntityId>._)).Returns(configuration);
    }

    [Fact]
    public async Task Start_WithAStoredConfiguration_StartsThePipelinesBeforeTheHubIsContacted()
    {
        var stored = Configuration(2);
        var harness = new ExecutionHarness(StoreWith(stored));

        await harness.Service.StartAsync(CancellationToken.None);

        A.CallTo(() => harness.AdapterService.StartupAsync(
                A<AdapterStartup>.That.Matches(s => s.TenantId == TenantId && s.Configuration == stored),
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly()
            .Then(A.CallTo(() => harness.HubClient.StartAsync(A<Func<bool, Task>>._, A<CancellationToken>._))
                .MustHaveHappenedOnceExactly());
        A.CallTo(() => harness.HubClient.RegisterAdapterAsync(A<RtEntityId>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Start_WithoutAStoredConfiguration_WaitsForTheRegistrationAsBefore()
    {
        var harness = new ExecutionHarness(StoreWith(null));

        await harness.Service.StartAsync(CancellationToken.None);

        A.CallTo(() => harness.AdapterService.StartupAsync(A<AdapterStartup>._,
            A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task CentreReturns_TheFirstRegistrationUpdatesTheRunningPipelinesWithoutARestart()
    {
        var store = StoreWith(Configuration(1));
        var harness = new ExecutionHarness(store);
        await harness.Service.StartAsync(CancellationToken.None);
        var current = Configuration(2);
        harness.ControllerReturns(current);

        await harness.Connect!(false);

        A.CallTo(() => harness.AdapterService.ShutdownAsync(A<AdapterShutdown>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => harness.AdapterService.StartupAsync(A<AdapterStartup>._,
            A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => harness.Registry.UpdatePipelinesAsync(TenantId, current.Pipelines,
            A<List<DeploymentUpdateErrorMessageDto>>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => store.SaveAsync(current, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Reconnect_AppliesTheConfigurationTheRegistrationReturns()
    {
        var store = StoreWith(Configuration(1));
        var harness = new ExecutionHarness(store);
        await harness.Service.StartAsync(CancellationToken.None);
        harness.ControllerReturns(Configuration(1));
        await harness.Connect!(false);

        // Meanwhile the last pipeline was removed centrally; the controller pushes nothing in that case.
        var empty = Configuration(0);
        harness.ControllerReturns(empty);
        await harness.Connect!(true);

        A.CallTo(() => harness.Registry.UpdatePipelinesAsync(TenantId, empty.Pipelines,
            A<List<DeploymentUpdateErrorMessageDto>>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => store.SaveAsync(empty, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task FirstStartWithTheSwitchOn_StoresTheConfigurationOfTheRegistration()
    {
        var store = StoreWith(null);
        var harness = new ExecutionHarness(store);
        await harness.Service.StartAsync(CancellationToken.None);
        var registered = Configuration(1);
        harness.ControllerReturns(registered);

        await harness.Connect!(false);

        A.CallTo(() => harness.AdapterService.StartupAsync(
                A<AdapterStartup>.That.Matches(s => s.Configuration == registered),
                A<List<DeploymentUpdateErrorMessageDto>>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => store.SaveAsync(registered, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    // ---- Encryption of the stored configuration ----

    private const string KnownSecret = "known-secret-7f3c91a2";

    private static AdapterConfigurationDto ConfigurationWithSecret() =>
        new(new RtEntityId(AdapterCkTypeId, OctoObjectId.GenerateNewId()), null,
        [
            new PipelineConfigurationDto(OctoObjectId.GenerateNewId(),
                new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()), false,
                $"transformations:\n  - type: Log@1\n    message: {KnownSecret}",
                [
                    new ConfigurationDto(OctoObjectId.GenerateNewId(),
                        new RtCkId<CkTypeId>("System.Communication/PostgreSqlConfiguration"), "server",
                        $"{{\"password\":\"{KnownSecret}\"}}")
                ])
        ]);

    [Fact]
    public async Task Encryption_ACopyOfTheFileWithoutTheKeyRevealsNoSecret()
    {
        using var directory = new TemporaryDirectory();
        var options = Options(directory.File("configuration.json"));
        var configuration = ConfigurationWithSecret();

        await FileStore(options).SaveAsync(configuration, TestContext.Current.CancellationToken);

        var bytes = await File.ReadAllBytesAsync(options.OfflineConfigurationFilePath!,
            TestContext.Current.CancellationToken);
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        // Searched in the raw file, as text and as base64 of the secret at all three alignments.
        Assert.Equal(0, CountOccurrences(text, KnownSecret));
        Assert.Equal(0, CountOccurrences(text, "password"));
        Assert.Equal(0, CountOccurrences(text, "PostgreSqlConfiguration"));
        foreach (var prefix in new[] { "", "a", "ab" })
        {
            var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(prefix + KnownSecret));
            Assert.Equal(0, CountOccurrences(text, encoded[(prefix.Length * 4 / 3 + 4)..^4]));
        }

        var loaded = await FileStore(options).LoadAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(loaded);
        Assert.Equal(KnownSecret, ExtractSecret(loaded));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal);
             index >= 0;
             index = text.IndexOf(value, index + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string ExtractSecret(AdapterConfigurationDto configuration) =>
        System.Text.Json.Nodes.JsonNode.Parse(configuration.Pipelines.Single().Configurations.Single()
            .ConfigurationValue)!["password"]!.GetValue<string>();

    [Fact]
    public async Task Encryption_AnotherKeyGivesNoConfiguration()
    {
        using var directory = new TemporaryDirectory();
        var options = Options(directory.File("configuration.json"));
        await FileStore(options).SaveAsync(ConfigurationWithSecret(), TestContext.Current.CancellationToken);
        var logger = new RecordingLogger<FileAdapterConfigurationStore>();

        await File.WriteAllBytesAsync(options.OfflineConfigurationKeyFilePath!,
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(FileAdapterConfigurationStore.KeyLength),
            TestContext.Current.CancellationToken);
        var loaded = await FileStore(options, logger).LoadAsync(TestContext.Current.CancellationToken);

        Assert.Null(loaded);
        Assert.Contains(logger.Warnings, w => w.Contains("cannot be decrypted", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(KnownSecret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Encryption_AChangedFileGivesNoConfiguration()
    {
        using var directory = new TemporaryDirectory();
        var options = Options(directory.File("configuration.json"));
        await FileStore(options).SaveAsync(ConfigurationWithSecret(), TestContext.Current.CancellationToken);
        var envelope = System.Text.Json.Nodes.JsonNode.Parse(
            await File.ReadAllTextAsync(options.OfflineConfigurationFilePath!, TestContext.Current.CancellationToken))!;
        var ciphertext = Convert.FromBase64String(envelope["ciphertext"]!.GetValue<string>());
        ciphertext[0] ^= 0x01;
        envelope["ciphertext"] = Convert.ToBase64String(ciphertext);
        await File.WriteAllTextAsync(options.OfflineConfigurationFilePath!, envelope.ToJsonString(),
            TestContext.Current.CancellationToken);

        Assert.Null(await FileStore(options).LoadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Encryption_AKeyInBase64IsAccepted()
    {
        using var directory = new TemporaryDirectory();
        var options = Options(directory.File("configuration.json"));
        Directory.CreateDirectory(directory.Path);
        await File.WriteAllTextAsync(options.OfflineConfigurationKeyFilePath!,
            Convert.ToBase64String(
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(FileAdapterConfigurationStore.KeyLength))
            + "\n", TestContext.Current.CancellationToken);

        await FileStore(options).SaveAsync(ConfigurationWithSecret(), TestContext.Current.CancellationToken);

        Assert.NotNull(await FileStore(options).LoadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Encryption_AKeyOfTheWrongLengthRefusesTheWrite()
    {
        using var directory = new TemporaryDirectory();
        var options = Options(directory.File("configuration.json"));
        Directory.CreateDirectory(directory.Path);
        await File.WriteAllBytesAsync(options.OfflineConfigurationKeyFilePath!, new byte[16],
            TestContext.Current.CancellationToken);
        var store = new FileAdapterConfigurationStore(Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<FileAdapterConfigurationStore>.Instance);

        var exception = await Assert.ThrowsAsync<AdapterException>(() =>
            store.SaveAsync(ConfigurationWithSecret(), TestContext.Current.CancellationToken));

        Assert.DoesNotContain(KnownSecret, exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(options.OfflineConfigurationFilePath));
    }

    [Fact]
    public async Task Encryption_AClearTextFileOfFormat1IsNotUsed()
    {
        using var directory = new TemporaryDirectory();
        var options = Options(directory.File("configuration.json"));
        EnsureKey(options);
        await File.WriteAllTextAsync(options.OfflineConfigurationFilePath!,
            $"{{\"formatVersion\":1,\"tenantId\":\"{TenantId}\",\"adapterRtId\":\"{options.AdapterRtId}\"," +
            $"\"adapterCkTypeId\":\"{AdapterCkTypeId}\",\"configuration\":{{\"pipelines\":[]}}}}",
            TestContext.Current.CancellationToken);
        var logger = new RecordingLogger<FileAdapterConfigurationStore>();

        var loaded = await FileStore(options, logger).LoadAsync(TestContext.Current.CancellationToken);

        Assert.Null(loaded);
        Assert.Contains(logger.Warnings, w => w.Contains("clear text", StringComparison.Ordinal));
    }

    [Fact]
    public void SwitchOn_WithoutAKeyFile_RefusesToStart()
    {
        var options = Options("/var/lib/adapter/configuration.json");
        options.OfflineConfigurationKeyFilePath = null;

        var exception = Assert.Throws<AdapterException>(() =>
            new ServiceCollection().AddAdapterConfigurationStore(options, isPoolMember: false));

        Assert.Contains("OfflineConfigurationKeyFilePath", exception.Message, StringComparison.Ordinal);
    }

    // ---- Safe defaults of the offline switch ----

    private static AdapterOptions ResolvedOptions(bool offlineStart, bool? readinessProbe, bool? recovery)
    {
        var values = new Dictionary<string, string?>
        {
            ["Adapter:OfflineStartEnabled"] = offlineStart.ToString()
        };
        if (readinessProbe != null)
        {
            values[OfflineStartAdapterOptionsDefaults.ReadinessProbeKey] = readinessProbe.ToString();
        }

        if (recovery != null)
        {
            values[OfflineStartAdapterOptionsDefaults.RegistrationRecoveryKey] = recovery.ToString();
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var startupOptions = Options(offlineStart ? "/var/lib/adapter/configuration.json" : null);
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.Configure<AdapterOptions>(o => configuration.GetSection("Adapter").Bind(o));
        services.AddAdapterConfigurationStore(startupOptions, isPoolMember: false);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<AdapterOptions>>().Value;
    }

    [Fact]
    public void Defaults_SwitchOff_NothingConfigured_BothStayOn()
    {
        var options = ResolvedOptions(offlineStart: false, readinessProbe: null, recovery: null);

        Assert.True(options.HubReadinessProbeEnabled);
        Assert.True(options.HubRegistrationRecoveryEnabled);
    }

    [Fact]
    public void Defaults_SwitchOff_ExplicitValuesWin()
    {
        var options = ResolvedOptions(offlineStart: false, readinessProbe: false, recovery: false);

        Assert.False(options.HubReadinessProbeEnabled);
        Assert.False(options.HubRegistrationRecoveryEnabled);
    }

    [Fact]
    public void Defaults_SwitchOn_NothingConfigured_BothAreOff()
    {
        var options = ResolvedOptions(offlineStart: true, readinessProbe: null, recovery: null);

        Assert.False(options.HubReadinessProbeEnabled);
        Assert.False(options.HubRegistrationRecoveryEnabled);
    }

    [Fact]
    public void Defaults_SwitchOn_ExplicitValuesWin()
    {
        var options = ResolvedOptions(offlineStart: true, readinessProbe: true, recovery: true);

        Assert.True(options.HubReadinessProbeEnabled);
        Assert.True(options.HubRegistrationRecoveryEnabled);
    }

    // ---- Readiness of the offline start ----

    [Fact]
    public async Task Readiness_PipelinesNotStarted_IsNotReady()
    {
        var store = A.Fake<Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries.IDurableEntryStore>();
        var check = new AdapterOfflineReadinessHealthCheck(() => false, store);

        var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        A.CallTo(() => store.CheckWritable()).MustNotHaveHappened();
    }

    [Fact]
    public async Task Readiness_StoreNotWritable_IsNotReady()
    {
        var store = A.Fake<Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries.IDurableEntryStore>();
        A.CallTo(() => store.CheckWritable()).Throws(new IOException("No space left on device"));
        var check = new AdapterOfflineReadinessHealthCheck(() => true, store);

        var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("No space left on device", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Readiness_PipelinesStartedAndStoreWritable_IsReady()
    {
        var store = A.Fake<Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries.IDurableEntryStore>();
        var check = new AdapterOfflineReadinessHealthCheck(() => true, store);

        var result = await check.CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        A.CallTo(() => store.CheckWritable()).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public void Readiness_SwitchOn_RegistersTheCheckWithTheReadyTag()
    {
        var services = new ServiceCollection();
        services.AddAdapterConfigurationStore(Options("/var/lib/adapter/configuration.json"), isPoolMember: false);
        using var provider = services.BuildServiceProvider();

        var registration = Assert.Single(
            provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
            r => r.Name == AdapterOfflineReadinessHealthCheck.Name);
        Assert.Contains("ready", registration.Tags);
        Assert.DoesNotContain("live", registration.Tags);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Generous;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition did not hold in time");
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
