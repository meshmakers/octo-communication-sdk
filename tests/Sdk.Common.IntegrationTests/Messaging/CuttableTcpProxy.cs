using System.Net;
using System.Net.Sockets;

namespace Sdk.Common.IntegrationTests.Messaging;

/// <summary>
///     A TCP relay between an adapter and the broker. <see cref="Cut" /> closes every connection and accepts no new one:
///     for the broker this is what the end of the adapter process looks like (no goodbye on the protocol level), while
///     the handlers of the "dead" adapter can still be observed in the test process.
/// </summary>
internal sealed class CuttableTcpProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cut = new();
    private readonly string _targetHost;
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
                    target.GetStream().CopyToAsync(client.GetStream(), _cut.Token));
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or IOException)
            {
                // cut, or one side has gone
            }
        }
    }
}
