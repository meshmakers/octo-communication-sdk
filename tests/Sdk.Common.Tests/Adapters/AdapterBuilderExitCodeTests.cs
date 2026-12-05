using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NLog;
using NLog.Config;
using NLog.Targets;

namespace Sdk.Common.Tests.Adapters;

/// <summary>
///     The builder shuts down the global NLog configuration, so these tests run alone.
/// </summary>
[CollectionDefinition(nameof(AdapterBuilderProcessCollection), DisableParallelization = true)]
public sealed class AdapterBuilderProcessCollection;

/// <summary>
///     The builder ends the process with a non-zero exit code when its host cannot be built or started,
///     so Kubernetes reports a crash instead of a clean exit.
/// </summary>
[Collection(nameof(AdapterBuilderProcessCollection))]
public sealed class AdapterBuilderExitCodeTests : IDisposable
{
    private const string StartupFailureReason = "datastore host mongo-unresolvable does not resolve";
    private const string BackgroundFailureReason = "pool lease renewal failed";

    private readonly string _workDirectory =
        Path.Combine(Path.GetTempPath(), "adapter-builder-exit-code-" + Guid.NewGuid().ToString("N"));

    private int? _terminatedWithExitCode;

    public AdapterBuilderExitCodeTests()
    {
        Directory.CreateDirectory(_workDirectory);
    }

    public void Dispose()
    {
        Directory.Delete(_workDirectory, recursive: true);
    }

    private AdapterBuilder CreateAdapterBuilder() =>
        new() { TerminateProcess = exitCode => _terminatedWithExitCode = exitCode };

    private static void RegisterMinimalAdapter(IServiceCollection services)
    {
        services.AddDataPipeline().RegisterEtlContext<IEtlContext>();
        services.AddSingleton(A.Fake<IAdapterService>());
    }

    [Fact]
    public void AConfigurationThatDoesNotBindEndsTheProcessWithANonZeroExitCodeAndNamesTheReason()
    {
        var memoryTarget = CaptureLogInMemory();

        CreateAdapterBuilder().Run([],
            configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{AdapterPoolMemberOptions.SectionName}:AdapterPoolTenantId"] = "accounting"
            }),
            (_, _) => { });

        Assert.Equal(AdapterHostRunGuard.FailureExitCode, _terminatedWithExitCode);
        var errorLines = memoryTarget.Logs
            .Where(line => line.StartsWith("ERROR|", StringComparison.Ordinal))
            .ToList();
        var errorLine = Assert.Single(errorLines);
        Assert.Contains(typeof(AdapterException).FullName!, errorLine, StringComparison.Ordinal);
        Assert.Contains("AdapterPoolRtId", errorLine, StringComparison.Ordinal);
    }

    [Fact]
    public void AStartupFailureAfterTheNLogReloadIsLoggedOnceAndEndsWithANonZeroExitCode()
    {
        var logFilePath = Path.Combine(_workDirectory, "adapter.log");
        var nlogConfigPath = Path.Combine(_workDirectory, "nlog.config");
        File.WriteAllText(nlogConfigPath,
            $$"""
             <nlog xmlns="http://www.nlog-project.org/schemas/NLog.xsd">
               <targets>
                 <target name="file" type="File" fileName="{{logFilePath}}" layout="${level:uppercase=true}|${message}" />
               </targets>
               <rules>
                 <logger name="*" minlevel="Info" writeTo="file" />
               </rules>
             </nlog>
             """);

        CreateAdapterBuilder().Run([],
            configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Adapter:NlogConfigPath"] = nlogConfigPath
            }),
            (_, services) =>
            {
                RegisterMinimalAdapter(services);
                services.AddSingleton<IHostedService>(_ =>
                    throw new InvalidOperationException(StartupFailureReason));
            });

        Assert.Equal(AdapterHostRunGuard.FailureExitCode, _terminatedWithExitCode);
        var errorLinesNamingTheReason = File.ReadAllLines(logFilePath)
            .Where(line => line.StartsWith("ERROR|", StringComparison.Ordinal))
            .Where(line => line.Contains(StartupFailureReason, StringComparison.Ordinal))
            .ToList();
        var errorLine = Assert.Single(errorLinesNamingTheReason);
        Assert.Contains(typeof(InvalidOperationException).FullName!, errorLine, StringComparison.Ordinal);
    }

    [Fact]
    public void AHostThatStopsOnRequestDoesNotTerminateTheProcess()
    {
        CreateAdapterBuilder().Run([],
            (_, services) =>
            {
                RegisterMinimalAdapter(services);
                services.AddHostedService<StopOnStartService>();
            });

        Assert.Null(_terminatedWithExitCode);
    }

    [Fact]
    public void ABackgroundServiceThatFaultsEndsTheProcessWithANonZeroExitCodeAndNamesTheReason()
    {
        var memoryTarget = CaptureLogInMemory();

        CreateAdapterBuilder().Run([],
            (_, services) =>
            {
                RegisterMinimalAdapter(services);
                services.AddHostedService<FaultingBackgroundService>();
            });

        Assert.Equal(AdapterHostRunGuard.FailureExitCode, _terminatedWithExitCode);
        var guardErrorLine = Assert.Single(memoryTarget.Logs, line =>
            line.StartsWith("ERROR|Adapter stopped because of an exception", StringComparison.Ordinal));
        Assert.Contains(typeof(FaultingBackgroundService).FullName!, guardErrorLine, StringComparison.Ordinal);
        Assert.Contains(BackgroundFailureReason, guardErrorLine, StringComparison.Ordinal);
    }

    [Fact]
    public void AHealthyAdapterWithSeveralBackgroundServicesThatStopsOnRequestLogsNoError()
    {
        var memoryTarget = CaptureLogInMemory();

        CreateAdapterBuilder().Run([],
            configuration => configuration.AddInMemoryCollection(HealthyAdapterConfiguration()),
            (_, services) =>
            {
                RegisterMinimalAdapter(services);
                services.AddSingleton<IHostedService>(_ => new RunsUntilStoppedService());
                services.AddSingleton<IHostedService>(_ => new RunsUntilStoppedService());
                services.AddHostedService<StopWhenStartedService>();
            });

        Assert.Null(_terminatedWithExitCode);
        Assert.DoesNotContain(memoryTarget.Logs, line => line.StartsWith("ERROR|", StringComparison.Ordinal));
    }

    /// <summary>
    ///     AB#10402: the order CI hit by chance, made deterministic. The stop is requested only after the
    ///     adapter execution service has begun to start, so it lands while the adapter is still connecting to
    ///     its (unreachable) hub. A stop before communication started is a normal shutdown, not an error.
    /// </summary>
    [Fact]
    public void AHealthyAdapterThatIsStoppedWhileItConnectsToItsHubLogsNoError()
    {
        var memoryTarget = CaptureLogInMemory();
        var adapterStarting = SignalWhenLogged(AdapterStartingMessage);

        CreateAdapterBuilder().Run([],
            configuration => configuration.AddInMemoryCollection(HealthyAdapterConfiguration()),
            (_, services) =>
            {
                RegisterMinimalAdapter(services);
                services.AddSingleton<IHostedService>(_ => new RunsUntilStoppedService());
                services.AddSingleton<IHostedService>(_ => new RunsUntilStoppedService());
                services.AddSingleton<IHostedService>(provider => new StopWhenSignalledService(
                    provider.GetRequiredService<IHostApplicationLifetime>(), adapterStarting.Task));
            });

        Assert.True(adapterStarting.Task.IsCompletedSuccessfully,
            "The adapter execution service never began to start, so the stop did not land while it connected.");
        Assert.Null(_terminatedWithExitCode);
        Assert.DoesNotContain(memoryTarget.Logs, line => line.StartsWith("ERROR|", StringComparison.Ordinal));
    }

    /// <summary>
    ///     A dedicated adapter with its identity set and a hub endpoint nothing listens on: the adapter
    ///     execution service is configured like a real one and keeps connecting until it is stopped. Without
    ///     an AdapterRtId it would log a configuration error whenever it got to run before the stop (AB#10402).
    /// </summary>
    private static Dictionary<string, string?> HealthyAdapterConfiguration() => new()
    {
        ["Adapter:AdapterRtId"] = "65d5e1c1a1b2c3d4e5f60718",
        ["Adapter:AdapterCkTypeId"] = "System.Communication/Adapter",
        ["Adapter:DedicatedTenantId"] = "exitcodetests",
        ["Adapter:CommunicationControllerServicesUri"] = "http://127.0.0.1:9/"
    };

    private const string AdapterStartingMessage = "Starting adapter...";

    private static TaskCompletionSource SignalWhenLogged(string message)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LogManager.Configuration!.AddRuleForAllLevels(new SignalTarget(message, signal));
        LogManager.ReconfigExistingLoggers();
        return signal;
    }

    private static MemoryTarget CaptureLogInMemory()
    {
        var memoryTarget = new MemoryTarget("memory") { Layout = "${level:uppercase=true}|${message}" };
        var loggingConfiguration = new LoggingConfiguration();
        loggingConfiguration.AddRuleForAllLevels(memoryTarget);
        LogManager.Configuration = loggingConfiguration;
        return memoryTarget;
    }

    private sealed class FaultingBackgroundService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException(BackgroundFailureReason);
        }
    }

    private sealed class RunsUntilStoppedService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private sealed class StopWhenStartedService(IHostApplicationLifetime applicationLifetime) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            applicationLifetime.ApplicationStarted.Register(applicationLifetime.StopApplication);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StopWhenSignalledService(IHostApplicationLifetime applicationLifetime, Task signal)
        : IHostedService
    {
        private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(30);

        public Task StartAsync(CancellationToken cancellationToken)
        {
            applicationLifetime.ApplicationStarted.Register(() => _ = StopWhenSignalledAsync());
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private async Task StopWhenSignalledAsync()
        {
            // Stop in any case, so a missing signal fails the test's assertion instead of hanging it.
            await Task.WhenAny(signal, Task.Delay(SignalTimeout));
            applicationLifetime.StopApplication();
        }
    }

    private sealed class SignalTarget(string message, TaskCompletionSource signal) : Target
    {
        protected override void Write(LogEventInfo logEvent)
        {
            if (string.Equals(logEvent.FormattedMessage, message, StringComparison.Ordinal))
            {
                signal.TrySetResult();
            }
        }
    }

    private sealed class StopOnStartService(IHostApplicationLifetime applicationLifetime) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            applicationLifetime.StopApplication();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
