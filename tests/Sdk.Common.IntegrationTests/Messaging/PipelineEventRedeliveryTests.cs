using System.Collections.Concurrent;
using System.Diagnostics;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sdk.Common.IntegrationTests.Messaging;

/// <summary>
///     What the broker and the event hub do with a pipeline data event that is not acknowledged yet when its endpoint
///     stops (redeploy) or its process ends.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PipelineEventRedeliveryTests(RabbitMqFixture broker, ITestOutputHelper output)
    : IClassFixture<RabbitMqFixture>
{
    private static readonly RoutedEventConsumerOptions OneAtATime = new() { PrefetchCount = 1, ConcurrentMessageLimit = 1 };

    private readonly string _prefix = "it" + Guid.NewGuid().ToString("N")[..12];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentQueue<string> _trace = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redeploy_WaitingHandlerThrowsItsCancellation_EventIsRetriedAndEndsInTheErrorQueue(bool duringStop)
    {
        await using var adapter = await StartAdapterAsync(broker.Host, broker.Port);
        using var redeploy = new CancellationTokenSource();
        await RedeployWhileWaitingAsync(adapter, redeploy, duringStop, _ => Task.FromException(new OperationCanceledException(redeploy.Token)));

        await RunNewEndpointAsync(adapter);

        // The event hub retries every exception in the process (1, 5 and 15 s), also a cancellation.
        Assert.True(Count("old A") == 4 && Count("new A") == 0 && Count("new B") == 1, TraceText);
        Assert.Equal((1, 0), (await broker.GetQueuesAsync(_prefix)).Single(q => q.Key.EndsWith("_error")).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redeploy_WaitingHandlerSendsTheEventBack_NewEndpointGetsItOnce(bool duringStop)
    {
        await using var adapter = await StartAdapterAsync(broker.Host, broker.Port);
        using var redeploy = new CancellationTokenSource();
        await RedeployWhileWaitingAsync(adapter, redeploy, duringStop, async message =>
        {
            await await adapter.Hub.SendAsync(new Uri("queue:events"), message, Ct);
            Trace($"sent back {message.Value}");
        });

        await RunNewEndpointAsync(adapter);
        output.WriteLine(TraceText);

        Assert.True(Count("new A") == 1 && Count("new B") == 1, TraceText);
        Assert.Equal((0, 0), Assert.Single(await broker.GetQueuesAsync(_prefix)).Value);
    }

    /// <summary>Two events; the first one waits until the redeploy ends its wait with <paramref name="onCancelled" />.</summary>
    private async Task RedeployWhileWaitingAsync(AdapterBus adapter, CancellationTokenSource redeploy, bool duringStop,
        Func<PipelineDataReceived, Task> onCancelled)
    {
        var waiting = new TaskCompletionSource();
        var old = adapter.Control.RegisterRoutedEventConsumer<PipelineDataReceived>("events", async (message, _) =>
        {
            Trace($"old {message.Value}");
            waiting.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, redeploy.Token);
            }
            catch (OperationCanceledException)
            {
                await onCancelled(message);
            }
        }, OneAtATime);
        await old.WaitUntilReadyAsync(Ct);
        await SendAsync(adapter, "A");
        await SendAsync(adapter, "B");
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Trace("redeploy");
        if (duringStop)
        {
            var stop = old.DisposeAsync();
            await redeploy.CancelAsync();
            await stop;
        }
        else
        {
            await redeploy.CancelAsync();
            await old.DisposeAsync();
        }

        Trace("old endpoint stopped");
        await DumpQueuesAsync();
    }

    [Fact]
    public async Task Redeploy_RunEndsWithinTheStop_EventIsAcknowledged()
    {
        await using var adapter = await StartAdapterAsync(broker.Host, broker.Port);
        await RedeployWhileProcessingAsync(adapter, TimeSpan.FromSeconds(5));

        await RunNewEndpointAsync(adapter);

        Assert.True(Count("old A done") == 1 && Count("new A") == 0 && Count("new B") == 1, TraceText);
        Assert.Equal((0, 0), Assert.Single(await broker.GetQueuesAsync(_prefix)).Value);
    }

    [Fact]
    public async Task Redeploy_RunOutlivesTheStop_FinishedEventIsDeliveredAgainWhenTheProcessEnds()
    {
        using var proxy = new CuttableTcpProxy(broker.Host, broker.Port);
        var adapter = await StartAdapterAsync("127.0.0.1", proxy.Port);
        await RedeployWhileProcessingAsync(adapter, TimeSpan.FromSeconds(45));
        await RunNewEndpointAsync(adapter);

        // The run has ended, but the endpoint that could acknowledge its event is gone.
        Assert.True(Count("old A done") == 1 && Count("new A") == 0, TraceText);
        Assert.Equal((0, 1), Assert.Single(await broker.GetQueuesAsync(_prefix)).Value);

        Trace("process ends");
        proxy.Cut();
        await using var next = await StartAdapterAsync(broker.Host, broker.Port);
        await RunNewEndpointAsync(next);

        Assert.True(Count("new A") == 1, TraceText);
    }

    /// <summary>Two events; the first one is processed for <paramref name="run" /> while the pipeline is redeployed.</summary>
    private async Task RedeployWhileProcessingAsync(AdapterBus adapter, TimeSpan run)
    {
        var started = new TaskCompletionSource();
        var old = adapter.Control.RegisterRoutedEventConsumer<PipelineDataReceived>("events", async (message, _) =>
        {
            Trace($"old {message.Value}");
            started.TrySetResult();
            await Task.Delay(run, Ct);
            Trace($"old {message.Value} done");
        }, OneAtATime);
        await old.WaitUntilReadyAsync(Ct);
        await SendAsync(adapter, "A");
        await SendAsync(adapter, "B");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Trace("redeploy");
        await old.DisposeAsync();
        Trace("old endpoint stopped");
        await DumpQueuesAsync();
    }

    [Fact]
    public async Task ProcessEnds_WhileOneEventIsProcessedAndOneWaits()
    {
        using var proxy = new CuttableTcpProxy(broker.Host, broker.Port);
        var dying = await StartAdapterAsync("127.0.0.1", proxy.Port);
        var both = new CountdownEvent(2);
        var dead = new TaskCompletionSource();

        // Default options: both events are delivered, one is processed, the other one waits for it.
        var old = dying.Control.RegisterRoutedEventConsumer<PipelineDataReceived>("events", async (message, _) =>
        {
            Trace($"old {message.Value}");
            both.Signal();
            await dead.Task;
        }, RoutedEventConsumerOptions.Default);
        await old.WaitUntilReadyAsync(Ct);

        await using var next = await StartAdapterAsync(broker.Host, broker.Port);
        await SendAsync(next, "A");
        await SendAsync(next, "B");
        Assert.True(both.Wait(TimeSpan.FromSeconds(20), Ct));
        await DumpQueuesAsync();

        Trace("process ends");
        proxy.Cut();
        await RunNewEndpointAsync(next);
        dead.SetResult();

        Assert.True(Count("new A") == 1 && Count("new B") == 1, TraceText);
        Assert.Equal((0, 0), Assert.Single(await broker.GetQueuesAsync(_prefix)).Value);
    }

    private async Task RunNewEndpointAsync(AdapterBus adapter)
    {
        var handle = adapter.Control.RegisterRoutedEventConsumer<PipelineDataReceived>("events", (message, _) =>
        {
            Trace($"new {message.Value}");
            return Task.CompletedTask;
        }, OneAtATime);

        // Longer than the in-process retries of the event hub (1 + 5 + 15 s).
        await Task.Delay(TimeSpan.FromSeconds(25), Ct);
        await DumpQueuesAsync();
        await handle.DisposeAsync();
    }

    private string TraceText => Environment.NewLine + string.Join(Environment.NewLine, _trace);

    private int Count(string entry) => _trace.Count(t => t.EndsWith(" " + entry));

    private void Trace(string text) => _trace.Enqueue($"{_clock.Elapsed.TotalSeconds,6:F1} {text}");

    private async Task DumpQueuesAsync()
    {
        foreach (var (name, count) in await broker.GetQueuesAsync(_prefix))
        {
            Trace($"  queue {name}: ready {count.Ready}, unacked {count.Unacknowledged}");
        }
    }

    private static async Task SendAsync(AdapterBus adapter, string value) =>
        await await adapter.Hub.SendAsync(new Uri("queue:events"),
            new PipelineDataReceived { Value = value, TransactionStartedDateTime = DateTime.UtcNow }, Ct);

    /// <summary>The event hub registered as <c>AdapterBuilder</c> does it, bus started by hand.</summary>
    private async Task<AdapterBus> StartAdapterAsync(string host, ushort port)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddDistributionEventHubWithOptions(o =>
        {
            o.InstancePrefix = _prefix;
            o.BrokerHost = host;
            o.BrokerPort = port;
            o.BrokerUser = RabbitMqFixture.User;
            o.BrokerPassword = RabbitMqFixture.Password;
        }, c =>
        {
            c.AutomaticallyStartBusDuringStartup = false;
            c.UniqueServiceAddress = "adapter_" + Guid.NewGuid().ToString("N");
        });
        var provider = services.BuildServiceProvider();
        var control = provider.GetRequiredService<IEventHubControl>();
        await control.StartAsync(Ct);
        return new AdapterBus(provider, control, provider.GetRequiredService<IDistributionEventHubService>());
    }

    private sealed record AdapterBus(ServiceProvider Provider, IEventHubControl Control, IDistributionEventHubService Hub)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await Control.StopAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                // a handler of the test still runs
            }

            await Provider.DisposeAsync();
        }
    }
}
