using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NLog;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Registers what depends on <see cref="AdapterOptions.OfflineStartEnabled" />. Shared by <c>AdapterBuilder</c> and
///     <c>WebAdapterBuilder</c>.
/// </summary>
internal static class AdapterOfflineStartServiceCollectionExtensions
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    ///     Adds the configuration store when the offline start is on. Throws when it is on without a file path: a silent
    ///     fallback would show only when the adapter has to start without the controller.
    /// </summary>
    public static IServiceCollection AddAdapterConfigurationStore(this IServiceCollection services,
        AdapterOptions startupOptions, bool isPoolMember)
    {
        if (!startupOptions.OfflineStartEnabled)
        {
            return services;
        }

        if (isPoolMember)
        {
            Logger.Warn("Adapter:OfflineStartEnabled is ignored: an adapter pool member gets its work only from the pool");
            return services;
        }

        if (string.IsNullOrWhiteSpace(startupOptions.OfflineConfigurationFilePath))
        {
            throw AdapterException.OfflineConfigurationFilePathNotSet();
        }

        services.TryAddSingleton<IAdapterConfigurationStore, FileAdapterConfigurationStore>();
        return services;
    }

    /// <summary>
    ///     Adds the execution reporter of a dedicated adapter. With the offline start on, the reports are sent in the
    ///     background; otherwise a run sends them itself.
    /// </summary>
    public static IServiceCollection AddAdapterExecutionReporter(this IServiceCollection services,
        AdapterOptions startupOptions)
    {
        if (!startupOptions.OfflineStartEnabled)
        {
            return services.AddSingleton<IPipelineExecutionReporter, AdapterPipelineExecutionReporter>();
        }

        services.AddSingleton<AdapterPipelineExecutionReporter>();
        return services.AddSingleton<IPipelineExecutionReporter>(provider => new BackgroundPipelineExecutionReporter(
            provider.GetRequiredService<AdapterPipelineExecutionReporter>(),
            provider.GetRequiredService<ILogger<BackgroundPipelineExecutionReporter>>()));
    }
}
