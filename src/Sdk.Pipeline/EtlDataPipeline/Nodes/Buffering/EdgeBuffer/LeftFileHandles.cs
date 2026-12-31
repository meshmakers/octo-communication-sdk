using System.Diagnostics;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;

/// <summary>
///     Closes the file handles that LiteDB leaves behind after a failure, with one forced garbage collection.
/// </summary>
/// <remarks>
///     LiteDB keeps no reference to these handles that this code can reach (<see cref="ReopeningLiteDatabase" /> lists
///     them), so only their finalizers close them, and on a quiet adapter the next collection can be far away. A
///     collection stops the whole process for a moment. It therefore runs only for a file that failed before and is
///     now in use, at most once per <see cref="Delay" /> for all databases of the process together, and at most
///     <see cref="MaxCollectionsInVain" /> times in a row for a file that stays in use: then another process holds it.
///     <para>
///         LiteDB can open a file although such a handle is left, and needs the file for itself only later, to cut off
///         an incomplete last page. A file that failed is therefore remembered after it was opened again, until one
///         collection has run for it or it is deleted.
///     </para>
/// </remarks>
internal sealed class LeftFileHandles(TimeProvider timeProvider, Action? collect = null)
{
    internal const int MaxCollectionsInVain = 6;

    private readonly Action _collect = collect ?? CollectGarbage;
    private readonly Dictionary<string, FailedFile> _failedFiles = [];
    private readonly Lock _lock = new();
    private readonly long _started = timeProvider.GetTimestamp();
    private TimeSpan _nextCollection = TimeSpan.Zero;

    /// <summary>The one instance of the process, so that many databases on one full disk share the limit.</summary>
    public static LeftFileHandles Shared { get; } = new(TimeProvider.System);

    /// <summary>Shortest time between two collections; only tests change it.</summary>
    internal TimeSpan Delay { get; set; } = TimeSpan.FromSeconds(10);

    internal int Collections { get; private set; }

    internal int RememberedFiles
    {
        get
        {
            lock (_lock)
            {
                return _failedFiles.Count;
            }
        }
    }

    // Not the time of day: an edge device can set its clock back.
    private TimeSpan Now => timeProvider.GetElapsedTime(_started);

    /// <summary>
    ///     Throws when the file was in use and it is too early for the next attempt.
    /// </summary>
    public void ThrowIfWaiting(string fileName)
    {
        lock (_lock)
        {
            if (_failedFiles.TryGetValue(fileName, out var file) && Now < file.NotBefore)
            {
                throw new IOException($"The database '{fileName}' is still in use after a failure and is opened again " +
                                      $"in {Math.Ceiling((file.NotBefore - Now).TotalSeconds)} seconds at the earliest.");
            }
        }
    }

    /// <summary>
    ///     Collects the garbage when the file failed before and the limits allow it. The caller tries the file again
    ///     when the result is <c>true</c>.
    /// </summary>
    public bool TryClose(string fileName, out TimeSpan pause)
    {
        pause = TimeSpan.Zero;
        lock (_lock)
        {
            if (!_failedFiles.TryGetValue(fileName, out var file) || file.CollectionsInVain >= MaxCollectionsInVain ||
                Now < _nextCollection)
            {
                return false;
            }

            var started = Stopwatch.GetTimestamp();
            _collect();
            pause = Stopwatch.GetElapsedTime(started);
            Collections++;
            file.CollectionsInVain++;
            file.CanHaveLeftHandle = false;
            _nextCollection = Now + Delay;
            return true;
        }
    }

    /// <summary>
    ///     A write to the file or its opening failed, so a handle can be left. A file that is only in use, without an
    ///     earlier failure, is not remembered: somebody else has it open, and the next call simply tries again.
    /// </summary>
    public void Failed(string fileName, bool isInUse)
    {
        lock (_lock)
        {
            if (!_failedFiles.TryGetValue(fileName, out var file))
            {
                if (isInUse)
                {
                    return;
                }

                _failedFiles[fileName] = file = new FailedFile();
            }

            if (isInUse)
            {
                file.NotBefore = file.CollectionsInVain >= MaxCollectionsInVain ? Now + Delay : _nextCollection;
            }
            else
            {
                file.CollectionsInVain = 0;
                file.CanHaveLeftHandle = true;
            }
        }
    }

    public void Opened(string fileName)
    {
        lock (_lock)
        {
            if (!_failedFiles.TryGetValue(fileName, out var file))
            {
                return;
            }

            if (!file.CanHaveLeftHandle)
            {
                _failedFiles.Remove(fileName);
                return;
            }

            // Nothing uses the left handle any more, so one collection is enough to close it. When the file is in use
            // after that one, somebody else holds it.
            file.CollectionsInVain = MaxCollectionsInVain - 1;
            file.NotBefore = TimeSpan.Zero;
        }
    }

    /// <summary>The file is deleted and its name is not used again.</summary>
    public void Deleted(string fileName)
    {
        lock (_lock)
        {
            _failedFiles.Remove(fileName);
        }
    }

    /// <summary>
    ///     Whether the file could not be opened because a handle is open that does not share it.
    /// </summary>
    public static bool IsInUse(Exception? e)
    {
        // Windows: sharing and lock violation. Elsewhere .NET gives the errno EWOULDBLOCK: 11 on Linux, 35 on macOS.
        return e is IOException &&
               (OperatingSystem.IsWindows()
                   ? e.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
                   : e.HResult == (OperatingSystem.IsMacOS() ? 35 : 11));
    }

    private static void CollectGarbage()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
    }

    private sealed class FailedFile
    {
        /// <summary>Whether a write or an opening failed and no collection ran for the file since.</summary>
        public bool CanHaveLeftHandle { get; set; }

        public int CollectionsInVain { get; set; }
        public TimeSpan NotBefore { get; set; }
    }
}
