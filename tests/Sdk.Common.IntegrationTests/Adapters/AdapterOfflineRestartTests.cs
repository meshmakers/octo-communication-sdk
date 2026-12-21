using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sdk.Common.IntegrationTests.Adapters;

/// <summary>
///     The offline restart of a dedicated adapter with a real host (<see cref="AdapterBuilder" />): with
///     <c>Adapter:OfflineStartEnabled=true</c> and a stored, encrypted configuration, the adapter is ready and answers
///     its first local pipeline call within 5 s of the host start while the communication controller, the identity
///     service and the broker cannot be reached - by a name that does not resolve, a refused connection, or a
///     connection that times out. With the switch off the adapter waits for its registration as before.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AdapterOfflineRestartTests : IDisposable
{
    private const string TenantId = "edgetenant";
    private const string AdapterCkTypeId = "System.Communication/Adapter";

    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "offline-restart-" + Guid.NewGuid().ToString("N"));

    private readonly string _adapterRtId = OctoObjectId.GenerateNewId().ToString();
    private readonly RtEntityId _pipelineRtEntityId = new("System.Communication/Pipeline", OctoObjectId.GenerateNewId());

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    /// <summary>How the centre cannot be reached: host and port of controller, identity and broker.</summary>
    public static TheoryData<string> UnreachableModes => ["nameNotResolving", "connectionRefused", "connectionTimingOut"];

    private static (string Host, int Port) Endpoint(string mode) => mode switch
    {
        // RFC 6761: .invalid never resolves.
        "nameNotResolving" => ("octo-centre.invalid", 443),
        "connectionRefused" => ("127.0.0.1", FreeLoopbackPort()),
        // Not routed: the connection attempt hangs until its own timeout.
        "connectionTimingOut" => ("10.255.255.1", 443),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null)
    };

    /// <summary>A loopback port nobody listens on: bound once to get a free number, then released.</summary>
    private static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private Dictionary<string, string?> Settings(string mode, bool offlineStartEnabled)
    {
        var (host, port) = Endpoint(mode);
        var baseUri = $"https://{host}:{port}/";
        return new Dictionary<string, string?>
        {
            ["Adapter:DedicatedTenantId"] = TenantId,
            ["Adapter:AdapterRtId"] = _adapterRtId,
            ["Adapter:AdapterCkTypeId"] = AdapterCkTypeId,
            ["Adapter:CommunicationControllerServicesUri"] = baseUri,
            ["Adapter:AssetRepositoryServicesUri"] = baseUri,
            ["Adapter:IssuerUri"] = baseUri,
            ["Adapter:ClientId"] = "edge-adapter-test",
            // A placeholder, not a credential: nothing can be reached to use it.
            ["Adapter:ClientSecret"] = "placeholder",
            ["Adapter:BrokerHost"] = host,
            ["Adapter:BrokerPort"] = port.ToString(),
            ["Adapter:MetricsSamplingEnabled"] = "false",
            ["Adapter:OfflineStartEnabled"] = offlineStartEnabled ? "true" : "false",
            ["Adapter:OfflineConfigurationFilePath"] = Path.Combine(_directory, "adapter-configuration.bin"),
            ["Adapter:OfflineConfigurationKeyFilePath"] = Path.Combine(_directory, "secret", "configuration.key"),
            ["DurableEntryStore:FilePath"] = Path.Combine(_directory, "durable-entries.db")
        };
    }

    /// <summary>
    ///     Writes the encrypted configuration a former run stored after its registration: one pipeline that is called
    ///     locally, writes the input into the durable store and reads it back.
    /// </summary>
    private async Task StoreConfigurationAsync(IReadOnlyDictionary<string, string?> settings)
    {
        var options = new AdapterOptions
        {
            DedicatedTenantId = TenantId,
            AdapterRtId = _adapterRtId,
            AdapterCkTypeId = AdapterCkTypeId,
            OfflineStartEnabled = true,
            OfflineConfigurationFilePath = settings["Adapter:OfflineConfigurationFilePath"],
            OfflineConfigurationKeyFilePath = settings["Adapter:OfflineConfigurationKeyFilePath"]
        };
        // The mounted secret.
        Directory.CreateDirectory(Path.GetDirectoryName(options.OfflineConfigurationKeyFilePath)!);
        await File.WriteAllBytesAsync(options.OfflineConfigurationKeyFilePath!,
            RandomNumberGenerator.GetBytes(FileAdapterConfigurationStore.KeyLength));

        const string pipeline = """
            triggers:
              - type: FromLocalTestCall@1
            transformations:
              - type: PutDurableEntry@1
                area: sales
                keyPath: $.id
                path: $.entry
              - type: GetDurableEntry@1
                area: sales
                keyPath: $.id
                targetPath: $.stored
            """;
        var configuration = new AdapterConfigurationDto(new RtEntityId(AdapterCkTypeId, new OctoObjectId(_adapterRtId)),
            null,
            [
                new PipelineConfigurationDto(OctoObjectId.GenerateNewId(), _pipelineRtEntityId, false, pipeline,
                    new List<ConfigurationDto>())
            ]);

        var store = new FileAdapterConfigurationStore(Microsoft.Extensions.Options.Options.Create(options),
            NullLogger<FileAdapterConfigurationStore>.Instance);
        await store.SaveAsync(configuration, CancellationToken.None);
    }

    private static IHost BuildHost(IReadOnlyDictionary<string, string?> settings) =>
        AdapterBuilder.CreateHostBuilder([], configuration => configuration.AddInMemoryCollection(settings),
            (_, services) =>
            {
                services.AddDataPipeline()
                    .RegisterTriggerNode<FromLocalTestCallNode>()
                    .RegisterEtlContext<IEtlContext>();
                services.AddSingleton<LocalTestCalls>();
                services.AddSingleton<IAdapterService, EdgeTestAdapterService>();
            }, null).Build();

    [Theory]
    [MemberData(nameof(UnreachableModes))]
    public async Task OfflineRestart_TheCentreUnreachable_ReadyAndFirstLocalPipelineCallWithin5Seconds(string mode)
    {
        var settings = Settings(mode, offlineStartEnabled: true);
        await StoreConfigurationAsync(settings);

        var stopwatch = Stopwatch.StartNew();
        using var host = BuildHost(settings);
        var startTask = host.StartAsync(TestContext.Current.CancellationToken);
        var calls = host.Services.GetRequiredService<LocalTestCalls>();
        var health = host.Services.GetRequiredService<HealthCheckService>();

        TimeSpan? readyAt = null;
        JsonNode? answer = null;
        while (stopwatch.Elapsed < Budget && (readyAt == null || answer == null))
        {
            if (readyAt == null)
            {
                var report = await health.CheckHealthAsync(r => r.Tags.Contains("ready"),
                    TestContext.Current.CancellationToken);
                if (report.Status == HealthStatus.Healthy && report.Entries.ContainsKey("AdapterOfflineReadiness"))
                {
                    readyAt = stopwatch.Elapsed;
                }
            }

            if (answer == null && calls.IsTriggerStarted)
            {
                answer = await calls.CallAsync(new JsonObject
                {
                    ["id"] = "receipt-1",
                    ["entry"] = new JsonObject { ["amount"] = 12.5 }
                }) as JsonNode;
            }

            if (readyAt == null || answer == null)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }

        var answeredAt = stopwatch.Elapsed;
        TestContext.Current.SendDiagnosticMessage(
            $"{mode}: ready after {readyAt?.TotalMilliseconds:F0} ms, first local pipeline call answered after {answeredAt.TotalMilliseconds:F0} ms");

        Assert.NotNull(readyAt);
        Assert.True(readyAt <= Budget, $"ready after {readyAt}");
        Assert.NotNull(answer);
        Assert.True(answeredAt <= Budget, $"first local pipeline call answered after {answeredAt}");
        Assert.Equal("""{"amount":12.5}""", answer["stored"]!.ToJsonString());
        // The bus start was handed to the background and did not hold the start.
        Assert.NotNull(host.Services.GetRequiredService<AdapterEventHubStarter>().BackgroundStart);

        await StopAsync(host, startTask);
    }

    [Fact]
    public async Task OfflineRestart_SwitchOff_TheAdapterWaitsForItsRegistrationAsBefore()
    {
        var settings = Settings("connectionRefused", offlineStartEnabled: false);
        await StoreConfigurationAsync(settings);

        using var host = BuildHost(settings);
        var startTask = host.StartAsync(TestContext.Current.CancellationToken);
        var calls = host.Services.GetRequiredService<LocalTestCalls>();

        // As long as the offline restart is given: nothing starts without the registration.
        await Task.Delay(Budget, TestContext.Current.CancellationToken);

        Assert.False(calls.IsTriggerStarted);
        Assert.Null(host.Services.GetService<IAdapterConfigurationStore>());
        Assert.IsType<AdapterPipelineExecutionReporter>(host.Services.GetRequiredService<IPipelineExecutionReporter>());
        Assert.False(host.Services.GetRequiredService<AdapterExecutionService>().IsAdapterStarted);

        await StopAsync(host, startTask);
    }

    /// <summary>Stops the host, bounded: a connection attempt that hangs must not hold the test run.</summary>
    private static async Task StopAsync(IHost host, Task startTask)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await host.StopAsync(stop.Token);
            await startTask.WaitAsync(stop.Token);
        }
        catch (Exception)
        {
            // The assertions are made; a start still waiting for the centre ends with the process.
        }
    }
}

/// <summary>Configuration of the test trigger <c>FromLocalTestCall@1</c>.</summary>
[NodeName("FromLocalTestCall", 1)]
public record FromLocalTestCallNodeConfiguration : TriggerNodeConfiguration;

/// <summary>A trigger called in the process, as a local client calls an edge adapter.</summary>
[NodeConfiguration(typeof(FromLocalTestCallNodeConfiguration))]
public sealed class FromLocalTestCallNode(LocalTestCalls calls) : ITriggerPipelineNode
{
    /// <inheritdoc />
    public Task StartAsync(ITriggerContext context)
    {
        calls.Context = context;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(ITriggerContext context)
    {
        calls.Context = null;
        return Task.CompletedTask;
    }
}

/// <summary>The local entry point of the test pipeline.</summary>
public sealed class LocalTestCalls
{
    private volatile ITriggerContext? _context;

    internal ITriggerContext? Context
    {
        get => _context;
        set => _context = value;
    }

    public bool IsTriggerStarted => _context != null;

    public Task<object?> CallAsync(object input) =>
        (_context ?? throw new InvalidOperationException("The pipeline is not registered"))
        .ExecuteAsync(new ExecutePipelineOptions(DateTime.UtcNow), input);
}

/// <summary>
///     An edge adapter: registers its pipelines and starts the bus through <see cref="AdapterEventHubStarter" />, which
///     with the offline start on does not wait for an unreachable broker.
/// </summary>
public sealed class EdgeTestAdapterService(IPipelineRegistryService registry, AdapterEventHubStarter eventHubStarter)
    : IAdapterService
{
    /// <inheritdoc />
    public async Task<bool> StartupAsync(AdapterStartup adapterStartup,
        List<DeploymentUpdateErrorMessageDto> errorMessages, CancellationToken stoppingToken)
    {
        var success = await registry.RegisterPipelinesAsync(adapterStartup.TenantId,
            adapterStartup.Configuration.Pipelines, errorMessages);
        await eventHubStarter.StartAsync(stoppingToken);
        return success;
    }

    /// <inheritdoc />
    public async Task ShutdownAsync(AdapterShutdown adapterShutdown, CancellationToken stoppingToken)
    {
        await registry.UnregisterAllPipelinesAsync(adapterShutdown.TenantId);
        await eventHubStarter.StopAsync(stoppingToken);
    }
}
