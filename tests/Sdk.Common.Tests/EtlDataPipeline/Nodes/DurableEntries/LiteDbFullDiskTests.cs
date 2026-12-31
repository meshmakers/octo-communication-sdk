using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     A disk that was full and has space again, for the edge buffer and the durable entry store. LiteDB fails in a
///     finalizer then, which ends the process, so each case runs in a process of its own (<c>LiteDbFullDiskProbe</c>).
/// </summary>
[Collection(FullDiskCollection.Name)]
public class LiteDbFullDiskTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("buffer", 1)]
    [InlineData("store", 1)]
    [InlineData("buffer", 1000)]
    [InlineData("store", 1000)]
    [InlineData("buffer-first", 1)]
    [InlineData("store-first", 1)]
    [InlineData("buffer-again", 1)]
    [InlineData("store-again", 1)]
    [InlineData("buffer-parallel", 1)]
    public async Task StorageFullThenFree_ProcessGoesOn_AndNothingIsLost(string kind, int failedWrites)
    {
        await RunProbe(DotnetHost(), [ProbeAssembly(), kind, "memory", failedWrites.ToString()]);
    }

    [Theory]
    [InlineData("buffer", 1)]
    [InlineData("store", 1)]
    [InlineData("buffer", 1000)]
    [InlineData("store", 1000)]
    [InlineData("buffer-first", 1)]
    [InlineData("store-first", 1)]
    [InlineData("buffer-again", 1)]
    [InlineData("store-again", 1)]
    [InlineData("store-limit", 1)]
    [InlineData("buffer-parallel", 1)]
    public async Task RealVolumeFullThenFree_ProcessGoesOn_AndNothingIsLost(string kind, int failedWrites)
    {
        Assert.SkipUnless(await CanMountTmpfs(), "needs Linux with unprivileged user namespaces");

        var folder = Directory.CreateTempSubdirectory("litedb-full-disk-");
        try
        {
            // A 16 MB tmpfs in a mount namespace of its own: a real "No space left on device" that nothing else sees.
            await RunProbe("unshare",
            [
                "-rm", "sh", "-c", "mount -t tmpfs -o size=16m tmpfs \"$1\" && exec \"$2\" \"$3\" \"$4\" \"$1\" \"$5\"",
                "sh", folder.FullName, DotnetHost(), ProbeAssembly(), kind, failedWrites.ToString()
            ]);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task PauseOfTheGarbageCollection_WithALargeHeap()
    {
        await RunProbe(DotnetHost(), [ProbeAssembly(), "pause", "memory", "1"]);
    }

    private static string ProbeAssembly() => Path.Combine(AppContext.BaseDirectory, "LiteDbFullDiskProbe.dll");

    /// <summary>The dotnet host of the runtime this test runs on.</summary>
    private static string DotnetHost()
    {
        var runtime = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory());
        return Path.GetFullPath(Path.Combine(runtime, "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
    }

    private static async Task<bool> CanMountTmpfs()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            var (exitCode, _) = await Run("unshare", ["-rm", "mount", "-t", "tmpfs", "tmpfs", "/mnt"]);
            return exitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    private async Task RunProbe(string file, string[] arguments)
    {
        var (exitCode, output) = await Run(file, arguments);
        outputHelper.WriteLine(output);
        Assert.True(exitCode == 0, $"exit code {exitCode}{Environment.NewLine}{output}");
    }

    private static async Task<(int ExitCode, string Output)> Run(string file, string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output + await error);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw;
        }
    }
}
