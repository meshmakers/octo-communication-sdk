using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Runs an adapter host and fails the run when one of its background services faulted, or cancelled
///     itself before a shutdown was requested. Once the host has started, the watch, not the host, stops the
///     host on such an end when <see cref="BackgroundServiceExceptionBehavior.StopHost" /> is configured and
///     every hosted service is the instance the host started, so it sees the end before any stop was requested.
///     A service that ends before the host has started is still under <see cref="BackgroundServiceExceptionBehavior.StopHost" />:
///     the host stops itself and rethrows the end from its stop, and the watch reads that rethrown exception to name the
///     service.
/// </summary>
internal sealed class BackgroundServiceWatch
{
    private readonly IReadOnlyList<BackgroundService> _backgroundServices;
    private readonly bool _watchesEveryHostedService;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly HostOptions _hostOptions;
    private readonly ConcurrentQueue<BackgroundService> _servicesCancelledBeforeStop = new();
    private IReadOnlyList<(Task ExecuteTask, Task EndRecording)> _endRecordings = [];
    private bool _stopsHostOnFailure;

    private BackgroundServiceWatch(IReadOnlyList<IHostedService> hostedServices, bool watchesEveryHostedService,
        IHostApplicationLifetime applicationLifetime, HostOptions hostOptions)
    {
        _backgroundServices = hostedServices.OfType<BackgroundService>().ToList();
        _watchesEveryHostedService = watchesEveryHostedService;
        _applicationLifetime = applicationLifetime;
        _hostOptions = hostOptions;
        applicationLifetime.ApplicationStarted.Register(WatchBackgroundServices);
    }

    internal static BackgroundServiceWatch For(IServiceProvider hostServices)
    {
        var hostedServices = hostServices.GetServices<IHostedService>().ToList();
        var hostedServicesResolvedAgain = hostServices.GetServices<IHostedService>();
        var watchesEveryHostedService =
            hostedServices.SequenceEqual(hostedServicesResolvedAgain, ReferenceEqualityComparer.Instance);
        return new BackgroundServiceWatch(hostedServices, watchesEveryHostedService,
            hostServices.GetRequiredService<IHostApplicationLifetime>(),
            hostServices.GetRequiredService<IOptions<HostOptions>>().Value);
    }

    internal void Run(Action runHost)
    {
        try
        {
            runHost();
        }
        catch (Exception hostFailure)
        {
            RecordEndsTheHostRethrew(hostFailure);
            Task.WaitAll(RecordingsOfEndedServices());
            ThrowIfAnyFailed();
            throw;
        }

        Task.WaitAll(RecordingsOfEndedServices());
        ThrowIfAnyFailed();
    }

    internal async Task RunAsync(Func<Task> runHost)
    {
        try
        {
            await runHost();
        }
        catch (Exception hostFailure)
        {
            RecordEndsTheHostRethrew(hostFailure);
            await Task.WhenAll(RecordingsOfEndedServices());
            ThrowIfAnyFailed();
            throw;
        }

        // Awaited, never blocked on: this code can run inline on the thread that is completing a service's
        // ExecuteTask, before that thread runs the watch's continuation on it; Task.WaitAll here would wait for itself.
        await Task.WhenAll(RecordingsOfEndedServices());
        ThrowIfAnyFailed();
    }

    private void WatchBackgroundServices()
    {
        var hostStopsOnFailure =
            _hostOptions.BackgroundServiceExceptionBehavior == BackgroundServiceExceptionBehavior.StopHost;
        if (hostStopsOnFailure && _watchesEveryHostedService)
        {
            _hostOptions.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
            _stopsHostOnFailure = true;
        }

        _endRecordings = _backgroundServices
            .Where(backgroundService => backgroundService.ExecuteTask != null)
            .Select(RecordEndOf)
            .ToList();
    }

    /// <summary>
    ///     A background service that ended before the host had started ended while the host still stopped itself on
    ///     such an end: the host signalled the stop and rethrows the end from its stop, so the watch's continuation
    ///     already saw a stop request. The rethrown exception is the one the service ended with; a cancelled service
    ///     found there cancelled itself, because the host leaves out a cancellation after a stop was requested.
    /// </summary>
    private void RecordEndsTheHostRethrew(Exception hostFailure)
    {
        var rethrownEnds = hostFailure is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions
            : (IReadOnlyCollection<Exception>)[hostFailure];
        foreach (var backgroundService in _backgroundServices)
        {
            if (backgroundService.ExecuteTask is not { IsCanceled: true } cancelledTask ||
                _servicesCancelledBeforeStop.Contains(backgroundService))
            {
                continue;
            }

            var cancellation = CancellationOf(cancelledTask);
            if (rethrownEnds.Any(rethrownEnd => ReferenceEquals(rethrownEnd, cancellation)))
            {
                _servicesCancelledBeforeStop.Enqueue(backgroundService);
            }
        }
    }

    private (Task ExecuteTask, Task EndRecording) RecordEndOf(BackgroundService backgroundService)
    {
        var executeTask = backgroundService.ExecuteTask!;
        var endRecording = executeTask.ContinueWith(endedTask => StopIfEndedBeforeStop(backgroundService, endedTask),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return (executeTask, endRecording);
    }

    private void StopIfEndedBeforeStop(BackgroundService backgroundService, Task endedTask)
    {
        if (_applicationLifetime.ApplicationStopping.IsCancellationRequested)
        {
            return;
        }

        if (endedTask.IsCanceled)
        {
            _servicesCancelledBeforeStop.Enqueue(backgroundService);
        }

        if (_stopsHostOnFailure && (endedTask.IsCanceled || endedTask.IsFaulted))
        {
            _applicationLifetime.StopApplication();
        }
    }

    private Task[] RecordingsOfEndedServices() =>
        _endRecordings
            .Where(endRecording => endRecording.ExecuteTask.IsCompleted)
            .Select(endRecording => endRecording.EndRecording)
            .ToArray();

    private void ThrowIfAnyFailed()
    {
        var faultedService = _backgroundServices.FirstOrDefault(backgroundService =>
            backgroundService.ExecuteTask is { IsFaulted: true });
        if (faultedService != null)
        {
            var fault = faultedService.ExecuteTask!.Exception!.InnerException!;
            throw new InvalidOperationException(
                $"Background service {faultedService.GetType().FullName} failed: {fault.GetType().FullName}: {fault.Message}",
                fault);
        }

        if (_servicesCancelledBeforeStop.TryPeek(out var cancelledService))
        {
            var cancellation = CancellationOf(cancelledService.ExecuteTask!);
            throw new InvalidOperationException(
                $"Background service {cancelledService.GetType().FullName} was cancelled before a shutdown was requested: {cancellation.GetType().FullName}: {cancellation.Message}",
                cancellation);
        }
    }

    private static OperationCanceledException CancellationOf(Task cancelledTask)
    {
        try
        {
            cancelledTask.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException cancellation)
        {
            return cancellation;
        }

        throw new UnreachableException();
    }
}
