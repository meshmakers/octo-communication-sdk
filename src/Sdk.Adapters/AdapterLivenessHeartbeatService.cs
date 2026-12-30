using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NLog;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Writes the liveness heartbeat file of a non-web adapter (AB#11759): a thread-pool timer rewrites
///     <see cref="AdapterOptions.LivenessHeartbeatFilePath" /> every <see cref="AdapterOptions.LivenessHeartbeatInterval" />,
///     so the file's modification time says when the runtime last ran managed code. A Kubernetes exec probe
///     restarts the container when the file is older than its limit.
/// </summary>
/// <remarks>
///     <para>
///         🔴 <b>Independent of the communication controller on purpose.</b> The health file
///         (<see cref="AdapterHealthFileService" />) follows the hub connection; a liveness probe on it would restart an
///         edge adapter that runs its pipelines offline. The heartbeat says only "the process is not frozen".
///     </para>
///     <para>
///         The incident behind it: a garbage collection hit a fatal runtime error, <c>abort()</c> did not end the
///         process (dotnet was PID 1 in its container), and every managed thread stayed frozen for hours. No in-process
///         watchdog can react to that; a probe that checks the file's age from outside can.
///     </para>
///     <para>
///         Registered as the first hosted service, so it starts before the start-up work of the others (token,
///         preflight, hub connect) and stops last. On a normal stop the file is deleted.
///     </para>
/// </remarks>
public sealed class AdapterLivenessHeartbeatService : IHostedService, IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    ///     Default path of the heartbeat file; the adapter charts probe this path.
    /// </summary>
    public const string DefaultHeartbeatFilePath = "/tmp/adapter-alive";

    /// <summary>
    ///     Shortest accepted interval; smaller configured values are raised to it.
    /// </summary>
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(10);

    private readonly AdapterOptions _options;
    private readonly object _sync = new();
    private Timer? _timer;
    private bool _stopped;
    private bool _writeFailureLogged;

    /// <summary>
    ///     Constructor
    /// </summary>
    public AdapterLivenessHeartbeatService(IOptions<AdapterOptions> options)
    {
        _options = options.Value;
    }

    /// <summary>
    ///     The file this instance writes.
    /// </summary>
    public string HeartbeatFilePath => string.IsNullOrWhiteSpace(_options.LivenessHeartbeatFilePath)
        ? DefaultHeartbeatFilePath
        : _options.LivenessHeartbeatFilePath!;

    /// <summary>
    ///     The effective interval (the configured one, at least <see cref="MinimumInterval" />).
    /// </summary>
    public TimeSpan Interval => _options.LivenessHeartbeatInterval < MinimumInterval
        ? MinimumInterval
        : _options.LivenessHeartbeatInterval;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.LivenessHeartbeatEnabled)
        {
            Logger.Info("Adapter liveness heartbeat is disabled (Adapter:LivenessHeartbeatEnabled=false)");
            return Task.CompletedTask;
        }

        Logger.Info("Adapter liveness heartbeat started, writing {HeartbeatFilePath} every {Interval}",
            HeartbeatFilePath, Interval);

        // First write synchronously: a startup probe can see the file as soon as the host starts its services.
        WriteHeartbeat();
        lock (_sync)
        {
            if (!_stopped)
            {
                _timer = new Timer(_ => WriteHeartbeat(), null, Interval, Interval);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            _stopped = true;
            _timer?.Dispose();
            _timer = null;
        }

        if (_options.LivenessHeartbeatEnabled)
        {
            RemoveHeartbeat();
            Logger.Info("Adapter liveness heartbeat stopped");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            _stopped = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void WriteHeartbeat()
    {
        lock (_sync)
        {
            // A timer callback already queued when StopAsync ran must not re-create the deleted file.
            if (_stopped)
            {
                return;
            }

            try
            {
                var path = HeartbeatFilePath;
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(path, DateTime.UtcNow.ToString("O"));
                // Explicit, so the age the probe reads never depends on how the file system stamps a rewrite.
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);

                if (_writeFailureLogged)
                {
                    _writeFailureLogged = false;
                    Logger.Info("Adapter liveness heartbeat written again to {HeartbeatFilePath}", path);
                }
            }
            catch (Exception ex)
            {
                // Logged once per outage: a read-only /tmp would otherwise flood the log every interval. The probe
                // restarts the container when the file stays old, which is the wanted outcome.
                if (!_writeFailureLogged)
                {
                    _writeFailureLogged = true;
                    Logger.Warn(ex, "Failed to write the adapter liveness heartbeat {HeartbeatFilePath}",
                        HeartbeatFilePath);
                }
            }
        }
    }

    private void RemoveHeartbeat()
    {
        try
        {
            if (File.Exists(HeartbeatFilePath))
            {
                File.Delete(HeartbeatFilePath);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to remove the adapter liveness heartbeat {HeartbeatFilePath}", HeartbeatFilePath);
        }
    }
}
