using Meshmakers.Octo.Sdk.Common.Adapters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Sdk.Common.Tests.Adapters;

/// <summary>
///     A background service that faults or cancels itself must fail the adapter run, so the process ends
///     with a non-zero exit code; a stop that was asked for must not.
/// </summary>
public sealed class BackgroundServiceWatchTests
{
    private const string FailureReason = "The request was canceled due to the configured HttpClient.Timeout";

    private static IHost BuildHost(Action<IServiceCollection> registerServices)
    {
        var hostBuilder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        registerServices(hostBuilder.Services);
        return hostBuilder.Build();
    }

    private static async Task RunWatchedAsync(IHost host, bool runsAsync)
    {
        var backgroundServiceWatch = BackgroundServiceWatch.For(host.Services);
        if (runsAsync)
        {
            await backgroundServiceWatch.RunAsync(() => host.RunAsync());
        }
        else
        {
            backgroundServiceWatch.Run(host.Run);
        }
    }

    private static Task RunWatchedWithinTimeoutAsync(IHost host) =>
        RunWatchedAsync(host, true).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(typeof(FaultingService), false)]
    [InlineData(typeof(FaultingService), true)]
    [InlineData(typeof(CancelsItselfAfterStartService), false)]
    [InlineData(typeof(CancelsItselfAfterStartService), true)]
    [InlineData(typeof(FaultWrappingACancellationService), false)]
    [InlineData(typeof(FaultThatIsACancellationService), false)]
    public async Task ABackgroundServiceThatEndsOnItsOwnFailsTheRunNamingServiceAndReason(Type serviceType,
        bool runsAsync)
    {
        using var host = BuildHost(services => services.AddSingleton(typeof(IHostedService), serviceType));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => RunWatchedAsync(host, runsAsync));

        Assert.Contains(serviceType.FullName!, failure.Message, StringComparison.Ordinal);
        Assert.Contains(FailureReason, failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A service that ends before the host has started ends while the host still stops itself on it
    ///     (StopHost), so the host signals the stop and rethrows the end from its stop before the watch starts watching.
    ///     The next hosted service holds the start until the host has signalled that stop, so the end always comes
    ///     before ApplicationStarted; before the fix the run ended with the host's raw exception.
    /// </summary>
    [Theory]
    [InlineData(typeof(FaultingService), false)]
    [InlineData(typeof(FaultingService), true)]
    [InlineData(typeof(CancelsItselfBeforeStartService), false)]
    [InlineData(typeof(CancelsItselfBeforeStartService), true)]
    public async Task ABackgroundServiceThatEndsBeforeTheHostStartedFailsTheRunNamingServiceAndReason(Type serviceType,
        bool runsAsync)
    {
        using var host = BuildHost(services =>
        {
            services.AddSingleton(typeof(IHostedService), serviceType);
            services.AddHostedService<HoldsTheStartUntilTheHostStopsService>();
        });
        var startHolder = host.Services.GetServices<IHostedService>().OfType<HoldsTheStartUntilTheHostStopsService>()
            .Single();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunWatchedAsync(host, runsAsync).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.True(startHolder.StopWasSignalledBeforeTheHostStarted);
        Assert.Contains(serviceType.FullName!, failure.Message, StringComparison.Ordinal);
        Assert.Contains(FailureReason, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStopRequestedWhileTheHostStartsDoesNotFailTheRun()
    {
        using var host = BuildHost(services =>
        {
            services.AddSingleton(new StoppingCallbackOrder(true));
            services.AddHostedService<EndsOnApplicationStoppingService>();
            services.AddHostedService<StopsWhileStartingService>();
        });

        var runFailure = await Record.ExceptionAsync(() => RunWatchedWithinTimeoutAsync(host));

        Assert.IsNotType<InvalidOperationException>(runFailure);
    }

    [Fact]
    public async Task AFaultWhileAnotherServiceIsStillStartingCancelsTheStartAndFailsTheRun()
    {
        using var host = BuildHost(services =>
        {
            services.AddHostedService<FaultingService>();
            services.AddHostedService<StartsUntilCancelledService>();
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => RunWatchedWithinTimeoutAsync(host));

        Assert.Contains(typeof(FaultingService).FullName!, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostedServiceTheWatchCannotSeeLeavesStoppingToTheHost()
    {
        using var host = BuildHost(services =>
        {
            services.AddTransient<IHostedService, FaultingService>();
            services.AddHostedService<RunsUntilStoppedService>();
        });

        var hostOptions = host.Services.GetRequiredService<IOptions<HostOptions>>().Value;

        // .NET 11 (Microsoft.Extensions.Hosting Host.cs v11.0.1:385-425): with StopHost the host stops itself on a
        // background service exception and then rethrows that exception from StopAsync, so the process exits
        // non-zero. Earlier versions swallowed it. A crashed background service must end the process with a
        // non-zero exit code (that is what Kubernetes needs), so the propagated exception is the expected result.
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => RunWatchedWithinTimeoutAsync(host));

        Assert.Contains(FailureReason, failure.Message, StringComparison.Ordinal);
        Assert.Equal(BackgroundServiceExceptionBehavior.StopHost, hostOptions.BackgroundServiceExceptionBehavior);
    }

    [Fact]
    public async Task ANormalShutdownWithoutABackgroundServiceExceptionCompletesWithoutException()
    {
        using var host = BuildHost(services =>
        {
            services.AddHostedService<RunsUntilStoppedService>();
            services.AddHostedService<StopsWhenStartedService>();
        });

        var runFailure = await Record.ExceptionAsync(() => RunWatchedWithinTimeoutAsync(host));

        Assert.Null(runFailure);
    }

    /// <summary>
    ///     The code after the host's run can run inline on the thread that completes a service's
    ///     ExecuteTask, before that thread runs the watch's continuation on it (about 4 % of the normal shutdowns of
    ///     the test above). Here the run ends inside a continuation registered before the watch's, so it always
    ///     does; a watch that blocked on its continuation there waited for itself and never returned.
    /// </summary>
    [Fact]
    public async Task ARunThatEndsWhileAServiceCompletesReturnsWithoutWaitingForItself()
    {
        var applicationLifetime = new ControlledApplicationLifetime();
        var service = new EndsWhenReleasedService();
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddSingleton<IHostApplicationLifetime>(applicationLifetime);
        services.AddSingleton<IHostedService>(service);
        await using var serviceProvider = services.BuildServiceProvider();
        var backgroundServiceWatch = BackgroundServiceWatch.For(serviceProvider);
        await service.StartAsync(TestContext.Current.CancellationToken);
        var hostRunEnded = new TaskCompletionSource();
        _ = service.ExecuteTask!.ContinueWith(_ => hostRunEnded.SetResult(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        applicationLifetime.NotifyStarted();
        var run = RunWithoutSynchronizationContext(() => backgroundServiceWatch.RunAsync(() => hostRunEnded.Task));

        _ = Task.Run(service.Release, TestContext.Current.CancellationToken);
        var runFailure = await Record.ExceptionAsync(() =>
            run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Null(runFailure);
        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStopThatWasAskedForDoesNotFailTheRunWhateverTheCallbackOrder(
        bool endsOnStoppingBeforeTheWatchExists)
    {
        using var host = BuildHost(services =>
        {
            services.AddSingleton(new StoppingCallbackOrder(endsOnStoppingBeforeTheWatchExists));
            services.AddSingleton<IHostedService>(_ => new RunsUntilStoppedService());
            services.AddHostedService<EndsOnApplicationStoppingService>();
            services.AddSingleton<IHostedService>(_ => new RunsUntilStoppedService());
            services.AddHostedService<StopsWhenStartedService>();
        });

        var runFailure = await Record.ExceptionAsync(() => RunWatchedAsync(host, false));

        Assert.Null(runFailure);
    }

    [Fact]
    public async Task AnAdapterThatIgnoresBackgroundFailuresKeepsRunningAfterAFaultAndFailsWhenItStops()
    {
        var faultObservation = new FaultObservation();
        using var host = BuildHost(services =>
        {
            services.Configure<HostOptions>(hostOptions =>
                hostOptions.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
            services.AddSingleton(faultObservation);
            services.AddHostedService<FaultingService>();
            services.AddHostedService<StopsAfterAFaultService>();
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => RunWatchedAsync(host, false));

        Assert.False(faultObservation.StopRequestedByTheFault);
        Assert.Contains(typeof(FaultingService).FullName!, failure.Message, StringComparison.Ordinal);
    }

    private static FaultingService FaultingServiceOf(IServiceProvider serviceProvider) =>
        serviceProvider.GetServices<IHostedService>().OfType<FaultingService>().Single();

    private sealed class FaultingService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new HttpRequestException(FailureReason);
        }
    }

    private sealed class CancelsItselfAfterStartService : BackgroundService
    {
        private readonly TaskCompletionSource _hostStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancelsItselfAfterStartService(IHostApplicationLifetime applicationLifetime)
        {
            applicationLifetime.ApplicationStarted.Register(() => _hostStarted.SetResult());
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await _hostStarted.Task;
            throw new TaskCanceledException(FailureReason, new TimeoutException());
        }
    }

    private sealed class CancelsItselfBeforeStartService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new TaskCanceledException(FailureReason, new TimeoutException());
        }
    }

    private sealed class HoldsTheStartUntilTheHostStopsService : IHostedService
    {
        private readonly IHostApplicationLifetime _applicationLifetime;
        private readonly TaskCompletionSource _stopSignalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HoldsTheStartUntilTheHostStopsService(IHostApplicationLifetime applicationLifetime)
        {
            _applicationLifetime = applicationLifetime;
            applicationLifetime.ApplicationStopping.Register(() => _stopSignalled.TrySetResult());
        }

        internal bool StopWasSignalledBeforeTheHostStarted { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await _stopSignalled.Task;
            StopWasSignalledBeforeTheHostStarted = !_applicationLifetime.ApplicationStarted.IsCancellationRequested;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    ///     Starts the run on this thread up to its first await, so it waits for the host's run before the service is
    ///     released, and without a synchronization context, so its continuation runs inline where the run ends.
    /// </summary>
    private static Task RunWithoutSynchronizationContext(Func<Task> startRun)
    {
        var synchronizationContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return startRun();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(synchronizationContext);
        }
    }

    private sealed class EndsWhenReleasedService : BackgroundService
    {
        private readonly TaskCompletionSource _released = new();

        internal void Release() => _released.SetResult();

        protected override async Task ExecuteAsync(CancellationToken stoppingToken) => await _released.Task;
    }

    private sealed class ControlledApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => _started.Token;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => _stopped.Token;

        public void StopApplication() => _stopping.Cancel();

        internal void NotifyStarted() => _started.Cancel();

        public void Dispose()
        {
            _started.Dispose();
            _stopping.Dispose();
            _stopped.Dispose();
        }
    }

    private sealed class StopsWhileStartingService : IHostedService
    {
        private readonly IHostApplicationLifetime _applicationLifetime;

        public StopsWhileStartingService(IHostApplicationLifetime applicationLifetime)
        {
            _applicationLifetime = applicationLifetime;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _applicationLifetime.StopApplication();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FaultWrappingACancellationService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException(FailureReason, new OperationCanceledException());
        }
    }

    private sealed class FaultThatIsACancellationService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Task.FromException(new OperationCanceledException(FailureReason));
    }

    private sealed class StartsUntilCancelledService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FaultObservation
    {
        internal bool StopRequestedByTheFault { get; set; }
    }

    private sealed class StopsAfterAFaultService : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly IHostApplicationLifetime _applicationLifetime;
        private readonly FaultObservation _faultObservation;
        private readonly TaskCompletionSource _hostStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StopsAfterAFaultService(IServiceProvider serviceProvider,
            IHostApplicationLifetime applicationLifetime, FaultObservation faultObservation)
        {
            _serviceProvider = serviceProvider;
            _applicationLifetime = applicationLifetime;
            _faultObservation = faultObservation;
            applicationLifetime.ApplicationStarted.Register(() => _hostStarted.SetResult());
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.WhenAll(_hostStarted.Task, Task.WhenAny(FaultingServiceOf(_serviceProvider).ExecuteTask!));
            await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None);
            _faultObservation.StopRequestedByTheFault = _applicationLifetime.ApplicationStopping.IsCancellationRequested;
            _applicationLifetime.StopApplication();
        }
    }

    private sealed class RunsUntilStoppedService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private sealed record StoppingCallbackOrder(bool RegisterBeforeTheWatchExists);

    private sealed class EndsOnApplicationStoppingService : BackgroundService
    {
        private readonly IHostApplicationLifetime _applicationLifetime;
        private readonly StoppingCallbackOrder _stoppingCallbackOrder;
        private readonly CancellationTokenSource _ownCancellation = new();

        public EndsOnApplicationStoppingService(IHostApplicationLifetime applicationLifetime,
            StoppingCallbackOrder stoppingCallbackOrder)
        {
            _applicationLifetime = applicationLifetime;
            _stoppingCallbackOrder = stoppingCallbackOrder;
            if (stoppingCallbackOrder.RegisterBeforeTheWatchExists)
            {
                RegisterOwnCancellationOnStopping();
            }
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_stoppingCallbackOrder.RegisterBeforeTheWatchExists)
            {
                RegisterOwnCancellationOnStopping();
            }

            return Task.Delay(Timeout.Infinite, _ownCancellation.Token);
        }

        public override void Dispose()
        {
            _ownCancellation.Dispose();
            base.Dispose();
        }

        private void RegisterOwnCancellationOnStopping() =>
            _applicationLifetime.ApplicationStopping.Register(_ownCancellation.Cancel);
    }

    private sealed class StopsWhenStartedService : IHostedService
    {
        public StopsWhenStartedService(IHostApplicationLifetime applicationLifetime)
        {
            applicationLifetime.ApplicationStarted.Register(applicationLifetime.StopApplication);
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
