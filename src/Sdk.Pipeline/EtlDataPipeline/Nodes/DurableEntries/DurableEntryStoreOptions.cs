using System.Reflection;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     Options of the <see cref="IDurableEntryStore" />, bound from the configuration section
///     <see cref="SectionName" /> by the adapter host.
/// </summary>
public class DurableEntryStoreOptions
{
    /// <summary>
    ///     Name of the configuration section the adapter host binds these options from.
    /// </summary>
    public const string SectionName = "DurableEntryStore";

    /// <summary>
    ///     Name of the database file when <see cref="FilePath" /> is not configured.
    /// </summary>
    public const string DefaultFileName = "durable-entries.db";

    /// <summary>
    ///     Creates the options with the default file path:
    ///     <c>&lt;LocalApplicationData&gt;/.&lt;entry assembly name&gt;/durable-entries.db</c>.
    /// </summary>
    public DurableEntryStoreOptions()
    {
        var appName = Assembly.GetEntryAssembly()?.GetName().Name;
        var appPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        FilePath = Path.Combine(appPath, $".{appName}", DefaultFileName);
    }

    /// <summary>
    ///     Full path of the one database file of the adapter. Its folder is created on first use.
    /// </summary>
    public string FilePath { get; set; }
}
