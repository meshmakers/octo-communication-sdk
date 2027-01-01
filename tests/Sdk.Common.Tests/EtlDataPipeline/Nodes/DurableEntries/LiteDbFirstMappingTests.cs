using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     The first use of a stored type by two threads at once. The mapping of a type is kept for the whole process, so each case runs in a process of its own (scenarios in <c>FirstMapping.cs</c> of the probe).
///     The member is the one before which the mapping is held open.
/// </summary>
[Collection(FullDiskCollection.Name)]
public class LiteDbFirstMappingTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("mapping-two-buffers", "Id")]
    [InlineData("mapping-two-buffers", "Data")]
    [InlineData("mapping-metadata", "Id")]
    [InlineData("mapping-one-buffer", "Id")]
    [InlineData("mapping-adapter", "Id")]
    [InlineData("mapping-durable", "-")]
    public async Task FirstUseByTwoThreads_EveryDataPointIsDelivered(string scenario, string member)
    {
        var (exitCode, output) = await Run(scenario, member);
        outputHelper.WriteLine(output);
        Assert.True(exitCode == 0, $"exit code {exitCode}{Environment.NewLine}{output}");
    }

    private static async Task<(int ExitCode, string Output)> Run(params string[] arguments)
    {
        var runtime = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory());
        var dotnet = Path.GetFullPath(Path.Combine(runtime, "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        using var process = Process.Start(new ProcessStartInfo(dotnet,
            [Path.Combine(AppContext.BaseDirectory, "LiteDbFullDiskProbe.dll"), .. arguments])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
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
