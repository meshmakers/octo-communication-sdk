using System.Net;
using System.Net.Sockets;

namespace Sdk.Common.IntegrationTests.Messaging;

/// <summary>
///     A TCP relay between an adapter and the broker. <see cref="Cut" /> closes every connection and accepts no new one:
///     for the broker this is what the end of the adapter process looks like (no goodbye on the protocol level), while
///     the handlers of the "dead" adapter can still be observed in the test process. <see cref="HoldAnswers" /> keeps back
///     what the broker sends, <see cref="ReleaseAnswers" /> lets it through again.
/// </summary>
internal sealed class CuttableTcpProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cut = new();
    private readonly string _targetHost;
    private volatile TaskCompletionSource _answers = Released();
    private readonly int _targetPort;

    public CuttableTcpProxy(string targetHost, int targetPort)
    {
        _targetHost = targetHost;
        _targetPort = targetPort;
        _listener.Start();
        Port = (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public ushort Port { get; }

    public void Cut()
    {
        _cut.Cancel();
        _listener.Stop();
    }

    public void HoldAnswers() => _answers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleaseAnswers() => _answers.TrySetResult();

    public void Dispose() => Cut();

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_cut.Token);
                _ = RelayAsync(client);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // cut
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var target = new TcpClient();
        using (client)
        {
            try
            {
                await target.ConnectAsync(_targetHost, _targetPort, _cut.Token);
                await Task.WhenAny(
                    client.GetStream().CopyToAsync(target.GetStream(), _cut.Token),
                    RelayAnswersAsync(target.GetStream(), client.GetStream()));
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or IOException)
            {
                // cut, or one side has gone
            }
        }
    }

    private async Task RelayAnswersAsync(NetworkStream broker, NetworkStream adapter)
    {
        var buffer = new byte[81920];
        int count;
        while ((count = await broker.ReadAsync(buffer, _cut.Token)) > 0)
        {
            await _answers.Task.WaitAsync(_cut.Token);
            await adapter.WriteAsync(buffer.AsMemory(0, count), _cut.Token);
        }
    }

    private static TaskCompletionSource Released()
    {
        var released = new TaskCompletionSource();
        released.SetResult();
        return released;
    }
}
