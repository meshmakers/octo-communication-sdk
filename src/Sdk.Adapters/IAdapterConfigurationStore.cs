using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Keeps the last configuration an adapter applied, so that it can start without the communication controller.
///     The adapter builders register it only when <see cref="AdapterOptions.OfflineStartEnabled" /> is on; its presence is
///     what switches the offline behaviour on.
/// </summary>
/// <remarks>
///     A configuration can hold secrets in clear text. An implementation never logs its content.
/// </remarks>
public interface IAdapterConfigurationStore
{
    /// <summary>
    ///     Reads the stored configuration of this adapter.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read</param>
    /// <returns>
    ///     The configuration, or null when there is none that this adapter can use (missing, unreadable, written by a newer
    ///     version or by another adapter). Never throws for such a configuration.
    /// </returns>
    Task<AdapterConfigurationDto?> LoadAsync(CancellationToken cancellationToken);

    /// <summary>
    ///     Replaces the stored configuration. When it throws, the configuration stored before is still complete.
    /// </summary>
    /// <param name="adapterConfiguration">The configuration the adapter runs with</param>
    /// <param name="cancellationToken">Cancels the write</param>
    Task SaveAsync(AdapterConfigurationDto adapterConfiguration, CancellationToken cancellationToken);
}
