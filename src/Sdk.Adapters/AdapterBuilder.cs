using Meshmakers.Octo.Common.DistributionEventHub.Configuration;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog;
using NLog.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     The adapter builder is used to start up an adapter.
/// </summary>
public class AdapterBuilder
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    internal Action<int> TerminateProcess { get; init; } = Environment.Exit;

    /// <summary>
    ///     Executes the startup of an adapter.
    /// </summary>
    /// <param name="args">Program arguments</param>
    /// <param name="postConfigureDelegate">A delegate to configure additional services after the SDK itself has been initialized.</param>
    /// <param name="configureDistributionEventHub">Configuration of the distribution event hub</param>
    public void Run(string[] args, Action<HostBuilderContext, IServiceCollection> postConfigureDelegate,
        Action<IDistributionEventHubConfiguration>? configureDistributionEventHub = null)
    {
        Run(args, null, postConfigureDelegate, configureDistributionEventHub);
    }

    /// <summary>
    ///     Executes the startup of an adapter.
    /// </summary>
    /// <param name="args">Program arguments</param>
    /// <param name="configureConfiguration">A delegate to build configuration.</param>
    /// <param name="configureServices">A delegate to configure additional services after the SDK itself has been initialized.</param>
    /// <param name="configureDistributionEventHub">Configuration of the distribution event hub</param>
    // ReSharper disable once MemberCanBePrivate.Global
    public void Run(string[] args, Action<IConfigurationBuilder>? configureConfiguration,
        Action<HostBuilderContext, IServiceCollection> configureServices,
        Action<IDistributionEventHubConfiguration>? configureDistributionEventHub = null)
    {
        IHostApplicationLifetime? applicationLifetime = null;
        int exitCode;
        try
        {
            exitCode = AdapterHostRunGuard.Run(() =>
            {
                Logger.Info($"Octo Mesh Adapter, Version {AssemblyMetadataReader.GetProductVersion()}");
                Logger.Info(AssemblyMetadataReader.GetCopyright());

                var host = CreateHostBuilder(args, configureConfiguration, configureServices,
                    configureDistributionEventHub).Build();
                applicationLifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

                var schemaOutputPath = GetSchemaOutputPath(args);
                if (schemaOutputPath != null)
                {
                    GeneratePipelineSchema(host, schemaOutputPath);
                    return;
                }

                BackgroundServiceWatch.For(host.Services).Run(host.Run);
            }, () => applicationLifetime?.ApplicationStopping.IsCancellationRequested == true, Logger);
        }
        finally
        {
            // Ensure to flush and stop internal timers/threads before application-exit (Avoid segmentation fault on Linux)
            LogManager.Shutdown();
        }

        if (exitCode != 0)
        {
            TerminateProcess(exitCode);
        }
    }

    /// <summary>
    /// Stops the adapter gracefully.
    /// </summary>
    public void Stop()
    {
        AdapterLifetimeManagement.Instance?.Stop();
    }

    internal static IHostBuilder CreateHostBuilder(string[] args,
        Action<IConfigurationBuilder>? configureConfiguration,
        Action<HostBuilderContext, IServiceCollection> configureServices,
        Action<IDistributionEventHubConfiguration>? configureDistributionEventHub)
    {
        var builder = Host.CreateDefaultBuilder(args);
        builder.ConfigureHostConfiguration(config =>
        {
            config
                .AddEnvironmentVariables("OCTO_")
                .AddCommandLine(args);

            configureConfiguration?.Invoke(config);
        });


        builder.ConfigureServices((b, services) =>
        {
            configureServices(b, services);

            services.Configure<AdapterOptions>(options =>
                b.Configuration.GetSection("Adapter").Bind(options));

            var startupOptions = new AdapterOptions();
            b.Configuration.GetSection("Adapter").Bind(startupOptions);

            // AB#4924 — see WebAdapterBuilder for the full rationale. A pool member has no
            // AdapterRtId and no DedicatedTenantId, and the dedicated IAdapterTenantScope registered
            // here would silently win over the lease-aware one.
            // AB#5303 item 5 — bind through the guard, not by hand. A section that is configured and
            // does not bind must stop the host here; the alternative is a process that composes as an
            // ordinary adapter and looks healthy while serving no pool.
            var poolMemberOptions = AdapterPoolMemberConfigurationGuard.BindAndVerify(b.Configuration);
            var isPoolMember = poolMemberOptions.IsEnabled;

            services.Configure<EdgeDataBufferConfiguration>(options =>
                b.Configuration.GetSection("EdgeDataBuffer").Bind(options));
            services.Configure<DurableEntryStoreOptions>(options =>
                b.Configuration.GetSection(DurableEntryStoreOptions.SectionName).Bind(options));

            // Continue with configuration
            services.AddSingleton<AdapterLifetimeManagement>();

            services.AddLogging(loggingBuilder =>
            {
                loggingBuilder.ClearProviders();
                // Central default: Information (override per deployment via OCTO_ADAPTER__MINIMUMLOGLEVEL).
                // RemoveLoggerFactoryFilter=false makes NLog honour this minimum instead of only the
                // per-repo nlog.config minlevel="Debug".
                loggingBuilder.SetMinimumLevel(startupOptions.MinimumLogLevel);
                LogManager.Setup().LoadConfigurationFromFile(startupOptions.NlogConfigPath);
                loggingBuilder.AddNLog(new NLogProviderOptions { RemoveLoggerFactoryFilter = false });
            });

            services.AddDistributionEventHubWithOptions(s =>
            {
                s.InstancePrefix = startupOptions.InstancePrefix;
                s.BrokerHost = startupOptions.BrokerHost;
                s.BrokerPort = startupOptions.BrokerPort;
                s.BrokerUser = startupOptions.BrokerUsername;
                s.BrokerPassword = startupOptions.BrokerPassword;
            }, c =>
            {
                c.AutomaticallyStartBusDuringStartup = false;
                c.UniqueServiceAddress = isPoolMember
                    ? $"adapterpool_{poolMemberOptions.EffectiveMemberId}"
                    : $"adapter_{startupOptions.AdapterRtId}";
                configureDistributionEventHub?.Invoke(c);
            });
            services.AddMessageEndpointMonitoring();
            // Starts the bus in the background when the offline start is on; a host may register its own first.
            services.TryAddSingleton<AdapterEventHubStarter>();

            // AB#5303 item 2. This was ServicePointManager.ServerCertificateValidationCallback,
            // which SocketsHttpHandler has ignored since .NET Core: the switch was inert, verified on
            // a running pool member where setting it changed nothing. ServerCertificateTrust reaches
            // all four HTTP stacks the SDK actually uses, and refuses in Production.
            if (startupOptions.IgnoreCertificateValidation)
            {
                ServerCertificateTrust.AllowAnyServerCertificate(
                    new NLogLoggerProvider().CreateLogger(nameof(ServerCertificateTrust)));
            }

            services.AddOptions<AdapterHubClientOptions>()
                .Configure<IOptions<AdapterOptions>>((options, toolOptions) =>
                {
                    // Connection-level: this is the adapter's OWN hub route, so the dedicated
                    // tenant is the right and only answer here (AB#4924).
                    options.TenantId = toolOptions.Value.DedicatedTenantId;
                    options.AdapterRtId = toolOptions.Value.AdapterRtId;
                    options.AdapterCkTypeId = toolOptions.Value.AdapterCkTypeId;
                    options.EndpointUri = toolOptions.Value.CommunicationControllerServicesUri;
                });

            if (!isPoolMember)
            {
                // AB#4924 increment 3 — the per-execution tenant, entered by EtlDataOrchestrator.
                // Singleton carrying an AsyncLocal: a DI scope does not flow across an async call
                // chain, the tenant of an execution must. See AdapterTenantScope.
                services.AddSingleton<IAdapterTenantScope, AdapterTenantScope>();
                // One-release deprecation window for OCTO_ADAPTER__TENANTID (eight charts set it).
                services
                    .AddSingleton<IPostConfigureOptions<AdapterOptions>, ConfigureLegacyAdapterTenantId>();
            }

            services.AddSingleton<IPipelineRegistryService, PipelineRegistryService>();
            services.AddSingleton<IServiceClientAccessToken, ServiceClientAccessToken>();

            // AB#5072 - the adapter's own service credential for the controller's adapter hub.
            // The access-token holder above is a singleton because the SDK's SignalR client reads it
            // on every (re)connect: AdapterAccessTokenService writes into the very instance
            // AdapterHubClient was handed, so a refresh reaches the next reconnect without any
            // notification path. Registered as a hosted service BEFORE every other hosted service so
            // its StartAsync (which acquires the first token) completes before the hub connects -
            // hosted services are started sequentially.
            // AB#5303 item 4 — first after the liveness heartbeat, before even the token service: a
            // workload pointed at datastores that do not exist should say so and stop, not acquire
            // credentials and wait for a lease to discover it.
            // AB#11759 — the liveness heartbeat goes to index 0, before every other hosted service, also those the
            // adapter's own configureServices delegate registered earlier: hosted services start in registration
            // order and stop in reverse, so the heartbeat file exists while the others start (token, hub connect,
            // offline start) and is removed last. It does not depend on the hub, so an edge adapter running
            // offline stays alive for the probe.
            services.Insert(0, ServiceDescriptor.Singleton<IHostedService, AdapterLivenessHeartbeatService>());
            services.AddHostedService<DatastoreHostPreflight>();

            // Read by the preflight above, the token service below and the adapter execution service.
            services.AddAdapterConfigurationStore(startupOptions, isPoolMember);

            services.AddSingleton<IConfigureOptions<AuthenticatorOptions>, ConfigureAdapterAuthenticatorOptions>();
            services.AddSingleton<IAuthenticatorClient, AuthenticatorClient>();
            // AB#5865 — on a pool member the own credential goes to the pool hub connection only; see
            // AddAdapterAccessTokenService.
            services.AddAdapterAccessTokenService(isPoolMember);

            if (isPoolMember)
            {
                // The management connection, the registration on every (re)connect, and the
                // heartbeat. Without this the member connects to nothing and is never leased.
                services.AddHostedService<AdapterPoolMemberService>();

                // AB#4924 AP-I5 — member recovery, see WebAdapterBuilder. No readiness check here:
                // a non-web host has no HTTP probe, exactly as on the dedicated branch.
                services.TryAddSingleton<IAdapterHubRegistrationState, AdapterHubRegistrationState>();
                services.AddHostedService<AdapterPoolHubRecoveryService>();

                // AB#5864 — a draining member exits once idle, so the pool replaces it.
                services.AddHostedService<AdapterPoolMemberDrainExitService>();
            }
            else
            {
                services.AddSingleton<AdapterHubCallbackService>();
                services.AddSingleton<IAdapterHubCallbacks>(provider =>
                    provider.GetRequiredService<AdapterHubCallbackService>());
                services.AddSingleton<IAdapterHubCallbackService>(provider =>
                    provider.GetRequiredService<AdapterHubCallbackService>());
                services.AddSingleton<IAdapterHubClient, AdapterHubClient>();
                services.AddAdapterExecutionReporter(startupOptions);
                // AB#5231: this process has a controller connection, so a pipeline data event to a
                // pipeline on another workload can wake that workload before it is published.
                services.AddSingleton<IPipelineDataEventTargetWaker, HubPipelineDataEventTargetWaker>();
                services.AddTransient<IPipelineDebugger, AdapterPipelineDebugger>();

                // Shared registration state: written by AdapterExecutionService on every (re)registration,
                // read by the recovery watchdog (AB#5409). Non-web adapters have no HTTP probe, so the
                // readiness check of WebAdapterBuilder has no counterpart here. The pool member's
                // counterpart is wired in the branch above (AP-I5).
                services.AddSingleton<IAdapterHubRegistrationState, AdapterHubRegistrationState>();
                services.AddSingleton<AdapterExecutionService>();
                services.AddHostedService<AdapterHealthFileService>();
                services.AddHostedService<AdapterMetricsSamplerService>();
                services.AddHostedService<AdapterHubRecoveryService>();

                if (startupOptions.UseHostedService)
                {
                    services.AddHostedService<HostedAdapterExecutionService>();
                }
            }
        });

        return builder;
    }

    private static string? GetSchemaOutputPath(string[] args)
    {
        const string flag = "--generate-pipeline-schema";
        for (var i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (i + 1 < args.Length)
            {
                return args[i + 1];
            }

            Logger.Error($"Missing output path after {flag}");
            return null;
        }

        return null;
    }

    private static void GeneratePipelineSchema(IHost host, string outputPath)
    {
        var schemaGenerator = host.Services.GetService<IPipelineSchemaGenerator>();
        if (schemaGenerator == null)
        {
            Logger.Error("IPipelineSchemaGenerator is not registered. Ensure AddDataPipeline() has been called.");
            return;
        }

        var schema = schemaGenerator.GenerateSchema();

        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(outputPath, schema);
        Logger.Info($"Pipeline schema written to {outputPath}");
    }
}