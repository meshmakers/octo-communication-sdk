using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Meshmakers.Octo.Sdk.Common.Web.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Sdk.Common.Web.Tests.HttpTriggers;

/// <summary>
///     An edge adapter built only on the SDK packages answers a local HTTP pipeline while the centre is down: the real
///     <see cref="WebAdapterBuilder" /> host runs in-process on a loopback port, the communication controller and the
///     identity service point to a port nothing listens on, the pipeline starts from the stored configuration (offline
///     start) and a caller with the site token gets the pipeline's answer.
/// </summary>
public class EdgeHostWithoutCentreTests
{
    private const string TenantId = "edgetenant";
    private const string SiteToken = "edge-site-token-for-this-test-only";

    /// <summary>
    ///     Upper bound for one answered call on a started host. The call runs a one-node pipeline on loopback, so this
    ///     bound only catches a call that waits for the unreachable centre (connect timeouts are seconds long).
    /// </summary>
    private static readonly TimeSpan MaxCallDuration = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

    private const string PipelineYaml = """
                                        triggers:
                                          - type: FromHttpRequest@2
                                            method: Post
                                            path: /orders
                                        transformations:
                                          - type: SetPrimitiveValue@1
                                            targetPath: $.answer
                                            value: accepted
                                            valueType: String
                                        """;

    [Fact]
    public async Task EdgeHost_WithTheCentreDown_AnswersALocalHttpPipeline()
    {
        var output = TestContext.Current.TestOutputHelper!;
        var cancellation = TestContext.Current.CancellationToken;
        using var folder = new TemporaryFolder();
        var nlogConfig = folder.File("nlog.config");
        await File.WriteAllTextAsync(nlogConfig,
            """<?xml version="1.0" encoding="utf-8"?><nlog><targets /><rules /></nlog>""", cancellation);

        var closedPort = FreeLoopbackPort();
        var hostPort = FreeLoopbackPort();
        var centre = $"http://127.0.0.1:{closedPort}/";
        var adapterRtId = OctoObjectId.GenerateNewId();
        var store = new StoredConfiguration(new AdapterConfigurationDto(
            new RtEntityId("System.Communication/Adapter", adapterRtId), null,
            new List<PipelineConfigurationDto>
            {
                new(OctoObjectId.GenerateNewId(),
                    new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId()), false,
                    PipelineYaml, new List<ConfigurationDto>())
            }));

        string[] args =
        [
            $"--urls=http://127.0.0.1:{hostPort}",
            $"--Adapter:DedicatedTenantId={TenantId}",
            $"--Adapter:AdapterRtId={adapterRtId}",
            "--Adapter:AdapterCkTypeId=System.Communication/Adapter",
            $"--Adapter:CommunicationControllerServicesUri={centre}",
            $"--Adapter:IssuerUri={centre}",
            "--Adapter:ClientId=edge-adapter",
            "--Adapter:ClientSecret=not-a-secret",
            $"--Adapter:NlogConfigPath={nlogConfig}",
            "--Adapter:OfflineStartEnabled=true",
            // Required by the offline start; never read, the test registers its own configuration store.
            $"--Adapter:OfflineConfigurationFilePath={folder.File("configuration.bin")}",
            $"--Adapter:OfflineConfigurationKeyFilePath={folder.File("configuration.key")}",
            $"--Adapter:HttpTrigger:SiteToken={SiteToken}",
            $"--DurableEntryStore:FilePath={folder.File("durable-entries.db")}"
        ];

        WebApplication? app = null;
        var exitCodes = new List<int>();
        var host = new WebAdapterBuilder { TerminateProcess = code => exitCodes.Add(code) };
        var run = Task.Run(() => host.RunAsync(args, builder =>
        {
            builder.Services.AddSingleton<IAdapterConfigurationStore>(store);
            builder.Services.AddSingleton<IAdapterService, EdgeAdapterService>();
            builder.Services.AddDataPipeline().AddHttpRequestTrigger();
        }, webApp =>
        {
            webApp.UseHttpRequestTriggers();
            app = webApp;
        }), cancellation);

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{hostPort}") };
        try
        {
            // The host starts and registers the pipeline from the stored configuration; the hub never connects.
            var startWatch = Stopwatch.StartNew();
            HttpResponseMessage? first = null;
            while (startWatch.Elapsed < StartTimeout && !run.IsCompleted)
            {
                first = await TrySendAsync(client, SiteToken, cancellation);
                if (first?.StatusCode == HttpStatusCode.OK)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellation);
            }

            Assert.False(run.IsCompleted, "The host stopped before the route answered");
            Assert.Equal(HttpStatusCode.OK, first?.StatusCode);
            output.WriteLine($"Route answered {startWatch.ElapsedMilliseconds} ms after the host start began");

            var callWatch = Stopwatch.StartNew();
            using var answered = await TrySendAsync(client, SiteToken, cancellation);
            callWatch.Stop();
            Assert.Equal(HttpStatusCode.OK, answered!.StatusCode);
            var body = await answered.Content.ReadAsStringAsync(cancellation);
            Assert.Contains("\"answer\":\"accepted\"", body);
            output.WriteLine($"One call with the centre down took {callWatch.Elapsed.TotalMilliseconds:F1} ms");
            Assert.True(callWatch.Elapsed < MaxCallDuration,
                $"The call took {callWatch.ElapsedMilliseconds} ms, more than {MaxCallDuration.TotalMilliseconds} ms");

            // The edge default caller check of the real host: no token, no answer from the pipeline.
            using var withoutToken = await TrySendAsync(client, null, cancellation);
            Assert.Equal(HttpStatusCode.Unauthorized, withoutToken!.StatusCode);

            // The centre was down for the whole test.
            Assert.False(IsListening(closedPort), "Something answered on the port of the centre");
        }
        finally
        {
            app?.Lifetime.StopApplication();
            await run.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }

        Assert.Empty(exitCodes);
    }

    private static async Task<HttpResponseMessage?> TrySendAsync(HttpClient client, string? siteToken,
        CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{TenantId}/orders")
        {
            Content = new StringContent("{\"order\":1}", Encoding.UTF8, "application/json")
        };
        if (siteToken != null)
        {
            request.Headers.Add(SiteTokenCallerCheck.SiteTokenHeader, siteToken);
        }

        try
        {
            return await client.SendAsync(request, cancellation);
        }
        catch (HttpRequestException)
        {
            return null; // Kestrel is not listening yet.
        }
    }

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool IsListening(int port)
    {
        using var probe = new TcpClient();
        try
        {
            probe.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>The adapter of the test: it starts and stops the pipelines it is given, nothing else.</summary>
    private sealed class EdgeAdapterService(IPipelineRegistryService registry) : IAdapterService
    {
        public async Task<bool> StartupAsync(AdapterStartup adapterStartup,
            List<DeploymentUpdateErrorMessageDto> errorMessages, CancellationToken stoppingToken) =>
            await registry.RegisterPipelinesAsync(adapterStartup.TenantId, adapterStartup.Configuration.Pipelines,
                errorMessages);

        public Task ShutdownAsync(AdapterShutdown adapterShutdown, CancellationToken stoppingToken) =>
            registry.UnregisterAllPipelinesAsync(adapterShutdown.TenantId);
    }

    /// <summary>The configuration the adapter stored after its last registration, kept in memory.</summary>
    private sealed class StoredConfiguration(AdapterConfigurationDto configuration) : IAdapterConfigurationStore
    {
        public Task<AdapterConfigurationDto?> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<AdapterConfigurationDto?>(configuration);

        public Task SaveAsync(AdapterConfigurationDto adapterConfiguration, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "edge-host-" + Guid.NewGuid().ToString("N"));

        public TemporaryFolder() => Directory.CreateDirectory(Path);

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, true);
            }
            catch (IOException)
            {
                // A file the stopped host still holds; the folder lies under the temp path.
            }
        }
    }
}
