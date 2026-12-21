using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     The safe defaults of <see cref="AdapterOptions.OfflineStartEnabled" />: with the switch on,
///     <see cref="AdapterOptions.HubReadinessProbeEnabled" /> and <see cref="AdapterOptions.HubRegistrationRecoveryEnabled" />
///     default to false, because both would act against an adapter that is meant to run while the controller is away
///     (not ready, or a restart after a long outage). A value configured explicitly still wins.
/// </summary>
internal sealed class OfflineStartAdapterOptionsDefaults(IConfiguration configuration)
    : IPostConfigureOptions<AdapterOptions>
{
    internal const string ReadinessProbeKey = "Adapter:" + nameof(AdapterOptions.HubReadinessProbeEnabled);
    internal const string RegistrationRecoveryKey = "Adapter:" + nameof(AdapterOptions.HubRegistrationRecoveryEnabled);

    public void PostConfigure(string? name, AdapterOptions options)
    {
        Apply(options, configuration);
    }

    /// <summary>
    ///     Sets the two hub options to false when the offline start is on and the configuration does not name them.
    /// </summary>
    internal static void Apply(AdapterOptions options, IConfiguration configuration)
    {
        if (!options.OfflineStartEnabled)
        {
            return;
        }

        if (configuration[ReadinessProbeKey] == null)
        {
            options.HubReadinessProbeEnabled = false;
        }

        if (configuration[RegistrationRecoveryKey] == null)
        {
            options.HubRegistrationRecoveryEnabled = false;
        }
    }
}

/// <summary>
///     Readiness of an adapter with the offline start on, independent of the communication controller: ready means
///     the pipelines are registered (the adapter implementation is started, from the stored configuration or after a
///     registration) and the durable entry store can be written.
/// </summary>
/// <param name="pipelinesStarted">
///     True while the adapter implementation, and with it its pipelines, is started
///     (<see cref="AdapterExecutionService.IsAdapterStarted" />).
/// </param>
/// <param name="store">The durable entry store of the adapter.</param>
internal sealed class AdapterOfflineReadinessHealthCheck(Func<bool> pipelinesStarted, IDurableEntryStore store)
    : IHealthCheck
{
    /// <summary>Name of the check in the health output.</summary>
    public const string Name = "AdapterOfflineReadiness";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (!pipelinesStarted())
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(
                "The pipelines of the adapter are not registered yet (no stored configuration started, no registration applied)."));
        }

        try
        {
            store.CheckWritable();
        }
        catch (Exception e)
        {
            // The type and message of a storage failure name neither a credential nor pipeline data.
            return Task.FromResult(HealthCheckResult.Unhealthy(
                $"The durable entry store cannot be written: {e.GetType().Name}: {e.Message}"));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            "The pipelines are registered and the durable entry store can be written."));
    }
}
