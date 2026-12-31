using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
/// Implementation of the pipeline execution service
/// </summary>
public sealed class PipelineRegistryService(
    ILogger<PipelineRegistryService> logger,
    IServiceProvider serviceProvider,
    IPipelineConfigurationSerializer pipelineConfigurationSerializer)
    : IPipelineRegistryService
{
    private readonly ConcurrentDictionary<Tuple<string, RtEntityId>, PipelineRegistration> _pipelineRegistrationsById =
        new();

    private readonly ConcurrentDictionary<Tuple<string, OctoObjectId>, ICollection<PipelineRegistration>>
        _pipelineRegistrationsByDataFlowId = new();

    private readonly ConcurrentDictionary<Tuple<string, RtEntityId>, PipelineConfigurationDto>
        _pipelineConfigurationsById = new();

    // Serializes all mutating registry operations. Full registration (adapter startup/tenant update)
    // and selective update (config deploy) can otherwise interleave and leave a stale
    // PipelineRegistration behind while the DTO map already holds the new configuration (AB#4559).
    private readonly SemaphoreSlim _registryLock = new(1, 1);

    // AB#11771: pipelines whose last registration attempt failed, and the time the set of registrations last
    // changed. Both let TryGetSettledPipelineRegistrations refuse a snapshot that may miss a pipeline.
    private readonly ConcurrentDictionary<Tuple<string, RtEntityId>, byte> _failedRegistrations = new();
    private DateTimeOffset _lastChangedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Bounds every wait on <see cref="_registryLock"/>. The lock used to be acquired unbounded;
    /// when an abandoned shutdown kept holding it (its trigger stop hung in a MassTransit
    /// endpoint stop), the next registration blocked forever with no log line while the pod
    /// reported healthy and Configured (AB#4968). Failing loudly turns that silent wedge into an
    /// error deployment result the controller can show - and the SignalR start loop retries, so
    /// the registration succeeds once the lock holder finishes or times out itself.
    /// </summary>
    internal TimeSpan RegistryLockTimeout { get; set; } = TimeSpan.FromMinutes(3);

    private int _announcedUpdates;

    /// <summary>
    /// Which pipelines the running operation changes, null while there is none. Under <see cref="_startSync" />, as the
    /// decision whether a run may start.
    /// </summary>
    private Func<Tuple<string, RtEntityId>, bool>? _isChanging;

    private readonly Lock _startSync = new();

    /// <inheritdoc />
    public bool IsUpdating => Volatile.Read(ref _announcedUpdates) > 0 || _registryLock.CurrentCount == 0;

    /// <inheritdoc />
    public IDisposable BeginUpdate()
    {
        Interlocked.Increment(ref _announcedUpdates);
        return new AnnouncedUpdate(this);
    }

    private sealed class AnnouncedUpdate(PipelineRegistryService registry) : IDisposable
    {
        private int _isEnded;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isEnded, 1) == 0)
            {
                Interlocked.Decrement(ref registry._announcedUpdates);
            }
        }
    }

    private async Task AcquireRegistryLockAsync(string operation)
    {
        if (!await _registryLock.WaitAsync(RegistryLockTimeout))
        {
            throw new TimeoutException(
                $"Timed out after {RegistryLockTimeout} waiting for the pipeline registry lock ({operation}). " +
                "A previous registry operation is stuck, most likely an abandoned shutdown whose trigger stop hangs (AB#4968).");
        }
    }

    /// <summary>
    /// From here on until the lock is released no guarded run of these pipelines starts.
    /// </summary>
    private void BeginChange(Func<Tuple<string, RtEntityId>, bool> isChanging)
    {
        lock (_startSync)
        {
            _isChanging = isChanging;
        }
    }

    private void ReleaseRegistryLock()
    {
        lock (_startSync)
        {
            _isChanging = null;
        }

        _registryLock.Release();
    }

    /// <summary>
    /// Whether this process is an adapter pool member (AB#4924), in which case a registration never
    /// starts the pipeline's trigger nodes (AB#5863 / AB#5828).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A member registers a borrower's pipeline only for the length of one lease, and the lease IS the
    /// trigger: the controller turns the borrower's cron ticks (AB#5278) and execute calls into queued
    /// work and the member runs it through <c>IAdapterLeaseWorkItem</c>, never through a trigger node.
    /// The triggers the controller can route that way are cron <c>FromPipelineTriggerEvent@1</c> and
    /// <c>FromExecutePipelineCommand@1</c>; process-bound triggers, <c>FromHttpRequest</c> and
    /// <c>FromPipelineDataEvent</c> are refused at deploy time by the leased gate. A trigger started on
    /// the member could only ever fire outside the lease bookkeeping - for another tenant's lease, or
    /// for none.
    /// </para>
    /// <para>
    /// Starting them anyway was harmful twice over: a <c>FromPipelineTriggerEvent@1</c> declared and
    /// bound the borrower's durable trigger queue on a bus the member never starts, consumed nothing
    /// and left the queue behind on release (AB#5828); and its stop then waited for the never-reached
    /// ready state of that endpoint (the AB#4968 pattern) until <c>TriggerStopTimeout</c>, so every such
    /// lease failed to release its tenant state and drained the member (AB#5863).
    /// </para>
    /// <para>
    /// Decided per process, not per call, and read from <see cref="IAdapterTenantScope.IsPoolMember"/>:
    /// that flag is not configurable, so a dedicated adapter cannot lose its triggers by environment
    /// variable. Resolved lazily and leniently (<c>as</c>, not a cast) so compositions without a tenant
    /// scope keep the dedicated behaviour.
    /// </para>
    /// </remarks>
    private bool IsPoolMemberProcess()
    {
        return _isPoolMember ??=
            (serviceProvider.GetService(typeof(IAdapterTenantScope)) as IAdapterTenantScope)?.IsPoolMember == true;
    }

    private bool? _isPoolMember;

    /// <inheritdoc />
    public async Task RegisterPipelineAsync(string tenantId, PipelineConfigurationDto pipelineConfiguration)
    {
        await AcquireRegistryLockAsync(nameof(RegisterPipelineAsync));
        try
        {
            var changed = CreateByIdKey(tenantId, pipelineConfiguration.PipelineRtEntityId);
            BeginChange(k => k.Equals(changed));
            await RegisterPipelineCoreAsync(tenantId, pipelineConfiguration);
        }
        finally
        {
            ReleaseRegistryLock();
        }
    }

    private async Task RegisterPipelineCoreAsync(string tenantId, PipelineConfigurationDto pipelineConfiguration)
    {
        var registrationKey = CreateByIdKey(tenantId, pipelineConfiguration.PipelineRtEntityId);
        MarkChanged();
        try
        {
            await RegisterPipelineCoreUnguardedAsync(tenantId, pipelineConfiguration);
            _failedRegistrations.TryRemove(registrationKey, out _);
        }
        catch
        {
            _failedRegistrations[registrationKey] = 0;
            throw;
        }
        finally
        {
            MarkChanged();
        }
    }

    private async Task RegisterPipelineCoreUnguardedAsync(string tenantId,
        PipelineConfigurationDto pipelineConfiguration)
    {
        logger.LogInformation(
            "Registering pipeline. TenantId: {TenantId}, PipelineRtEntityId: {PipelineRtEntityId}, DataFlowRtId: {DataFlowRtId}, ConfigurationFingerprint: {ConfigurationFingerprint}",
            tenantId, pipelineConfiguration.PipelineRtEntityId, pipelineConfiguration.DataFlowRtId,
            ComputeConfigurationFingerprint(pipelineConfiguration.Configurations));

        // Load and check configuration
        var configurationRoot =
            await pipelineConfigurationSerializer.DeserializeAsync(pipelineConfiguration.NodeConfiguration);

        if (configurationRoot.Triggers == null)
        {
            throw PipelineExecutionException.PipelineTriggerMissing(tenantId, pipelineConfiguration.PipelineRtEntityId);
        }

        // Before a surviving registration is replaced: settings that make no sense are refused at deployment.
        var policyResolver =
            serviceProvider.GetService(typeof(PipelineRunPolicyResolver)) as PipelineRunPolicyResolver ??
            new PipelineRunPolicyResolver(new OptInPipelineRunDefaultPolicy());
        foreach (var trigger in configurationRoot.Triggers)
        {
            policyResolver.Resolve(trigger);
        }

        foreach (var deprecatedNode in NodeDeprecationInspector.FindDeprecatedNodes(configurationRoot))
        {
            logger.LogWarning(
                "Pipeline uses deprecated node {NodeQualifiedName}. TenantId: {TenantId}, PipelineRtEntityId: {PipelineRtEntityId}, DataFlowRtId: {DataFlowRtId}. {DeprecationMessage}",
                deprecatedNode.QualifiedName, tenantId, pipelineConfiguration.PipelineRtEntityId,
                pipelineConfiguration.DataFlowRtId, deprecatedNode.Message ?? string.Empty);
        }

        var byIdKey = CreateByIdKey(tenantId, pipelineConfiguration.PipelineRtEntityId);

        // A surviving registration must never coexist with the new configuration: the former TryAdd
        // silently kept the old GlobalConfiguration while the DTO map already held the new one, so
        // every further redeploy was skipped as "unchanged" until a process restart (AB#4559).
        if (_pipelineRegistrationsById.ContainsKey(byIdKey))
        {
            logger.LogError(
                "A registration for pipeline {PipelineRtEntityId} (tenant {TenantId}) unexpectedly still exists and is replaced. This indicates a missed unregister.",
                pipelineConfiguration.PipelineRtEntityId, tenantId);
            await UnregisterPipelineCoreAsync(tenantId, pipelineConfiguration.PipelineRtEntityId);
        }

        var globalConfiguration = new GlobalConfiguration(pipelineConfiguration.Configurations);

        // Register pipeline
        var pipelineRegistration = new PipelineRegistration(tenantId, pipelineConfiguration.DataFlowRtId,
            pipelineConfiguration.PipelineRtEntityId,
            pipelineConfiguration.IsDebuggingEnabled, configurationRoot, globalConfiguration,
            new Dictionary<string, object?>()) { TimeProvider = GetTimeProvider() };

        // Before its triggers start: an event that waited in the queue arrives as soon as its trigger listens (AB#11890).
        _pipelineRegistrationsById[byIdKey] = pipelineRegistration;

        // Start trigger nodes - except on a pool member, where work arrives only through the lease
        // (AB#5863 / AB#5828). See IsPoolMemberProcess.
        if (IsPoolMemberProcess())
        {
            logger.LogDebug(
                "Trigger nodes of pipeline {PipelineRtEntityId} (tenant {TenantId}) are not started: this process is an adapter pool member and receives the pipeline's work through its lease only",
                pipelineConfiguration.PipelineRtEntityId, tenantId);
        }
        else
        {
            try
            {
                await pipelineRegistration.StartTriggerPipelineNodesAsync(serviceProvider);
            }
            catch
            {
                _pipelineRegistrationsById.TryRemove(byIdKey, out _);
                throw;
            }
        }

        _pipelineConfigurationsById[byIdKey] = pipelineConfiguration;
        var list = _pipelineRegistrationsByDataFlowId.GetOrAdd(
            CreateDataFlowIdKey(tenantId, pipelineConfiguration.DataFlowRtId),
            new List<PipelineRegistration>());
        list.Add(pipelineRegistration);
    }

    /// <inheritdoc />
    public async Task<bool> RegisterPipelinesAsync(string tenantId,
        ICollection<PipelineConfigurationDto> pipelineConfigurations,
        List<DeploymentUpdateErrorMessageDto> deploymentErrorMessages)
    {
        await AcquireRegistryLockAsync(nameof(RegisterPipelinesAsync));
        try
        {
            BeginChange(_ => true);

            // Unregister any surviving registrations so their trigger nodes are stopped; a bare
            // Clear() would leave them running unmanaged (AB#4559).
            foreach (var byIdKey in _pipelineRegistrationsById.Keys.ToArray())
            {
                try
                {
                    await UnregisterPipelineCoreAsync(byIdKey.Item1, byIdKey.Item2);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e,
                        "Failed to stop surviving pipeline registration {PipelineRtEntityId} (tenant {TenantId}) before full re-registration",
                        byIdKey.Item2, byIdKey.Item1);
                }
            }

            _pipelineRegistrationsById.Clear();
            _pipelineRegistrationsByDataFlowId.Clear();
            _pipelineConfigurationsById.Clear();
            _failedRegistrations.Clear();
            MarkChanged();

            logger.LogInformation(
                "Registering multiple pipelines for tenant {TenantId}. Pipeline count: {PipelineCount}",
                tenantId, pipelineConfigurations.Count);

            var success = true;
            foreach (var pipelineConfiguration in pipelineConfigurations)
            {
                success &= await TryRegisterPipelineCoreAsync(tenantId, pipelineConfiguration,
                    deploymentErrorMessages);
            }

            return success;
        }
        finally
        {
            ReleaseRegistryLock();
        }
    }

    /// <inheritdoc />
    public async Task UnregisterPipelineAsync(string tenantId, RtEntityId pipelineRtEntityId)
    {
        await AcquireRegistryLockAsync(nameof(UnregisterPipelineAsync));
        try
        {
            var removed = CreateByIdKey(tenantId, pipelineRtEntityId);
            BeginChange(k => k.Equals(removed));
            await UnregisterPipelineCoreAsync(tenantId, pipelineRtEntityId);
        }
        finally
        {
            ReleaseRegistryLock();
        }
    }

    /// <summary>
    /// Stops the triggers of the pipeline and removes it afterwards, also when a trigger failed to stop. What a trigger
    /// still accepts while it stops, for example an event the broker had delivered already, thus runs with the old
    /// definition; the other way round it met no pipeline and was lost (AB#11890). Runs under the concurrency setting are
    /// held back by <see cref="BeginChange" /> meanwhile.
    /// </summary>
    private async Task UnregisterPipelineCoreAsync(string tenantId, RtEntityId pipelineRtEntityId)
    {
        var byIdKey = CreateByIdKey(tenantId, pipelineRtEntityId);
        MarkChanged();
        try
        {
            if (_pipelineRegistrationsById.TryGetValue(byIdKey, out var registration))
            {
                await registration.StopTriggerPipelineNodesAsync();
            }
        }
        finally
        {
            RemoveRegistration(tenantId, byIdKey);
            MarkChanged();
        }
    }

    private void RemoveRegistration(string tenantId, Tuple<string, RtEntityId> byIdKey)
    {
        _failedRegistrations.TryRemove(byIdKey, out _);
        _pipelineConfigurationsById.TryRemove(byIdKey, out _);
        if (_pipelineRegistrationsById.TryRemove(byIdKey, out var pipelineExecutionItem))
        {
            var dataPipelineIdKey = CreateDataFlowIdKey(tenantId, pipelineExecutionItem.DataFlowRtId);
            if (_pipelineRegistrationsByDataFlowId.TryGetValue(dataPipelineIdKey, out var list))
            {
                list.Remove(pipelineExecutionItem);
                if (list.Count == 0)
                {
                    _pipelineRegistrationsByDataFlowId.TryRemove(dataPipelineIdKey, out _);
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task UnregisterAllPipelinesAsync(string tenantId)
    {
        await AcquireRegistryLockAsync(nameof(UnregisterAllPipelinesAsync));
        try
        {
            BeginChange(k => k.Item1 == tenantId.NormalizeString());
            foreach (var kvp in _pipelineRegistrationsByDataFlowId.Where(x =>
                         x.Key.Item1 == tenantId.NormalizeString()))
            {
                var pipelineExecutionItems = kvp.Value.ToArray();

                foreach (var pipelineExecutionItem in pipelineExecutionItems)
                {
                    await UnregisterPipelineCoreAsync(tenantId, pipelineExecutionItem.PipelineRtEntityId);
                }
            }
        }
        finally
        {
            ReleaseRegistryLock();
        }
    }

    /// <inheritdoc />
    public async Task<bool> UpdatePipelinesAsync(string tenantId,
        ICollection<PipelineConfigurationDto> pipelineConfigurations,
        List<DeploymentUpdateErrorMessageDto> deploymentErrorMessages)
    {
        await AcquireRegistryLockAsync(nameof(UpdatePipelinesAsync));
        try
        {
            // Build lookup of new configurations by PipelineRtEntityId
            var newConfigsByPipelineId = new Dictionary<RtEntityId, PipelineConfigurationDto>();
            foreach (var config in pipelineConfigurations)
            {
                newConfigsByPipelineId[config.PipelineRtEntityId] = config;
            }

            // A pipeline that failed to register and is no longer configured cannot be missing any more (AB#11771)
            foreach (var failedKey in _failedRegistrations.Keys.Where(k =>
                         k.Item1 == tenantId.NormalizeString() && !newConfigsByPipelineId.ContainsKey(k.Item2)).ToList())
            {
                _failedRegistrations.TryRemove(failedKey, out _);
            }

            // Find pipelines to remove (registered but not in new config)
            var currentPipelineIds = GetRegisteredPipelines(tenantId).ToList();
            var toRemove = currentPipelineIds.Where(id => !newConfigsByPipelineId.ContainsKey(id)).ToList();

            // Find pipelines to add or update (new or changed)
            var toAddOrUpdate = new List<PipelineConfigurationDto>();
            foreach (var newConfig in pipelineConfigurations)
            {
                var key = CreateByIdKey(tenantId, newConfig.PipelineRtEntityId);
                if (_pipelineConfigurationsById.TryGetValue(key, out var existingConfig))
                {
                    if (!existingConfig.Equals(newConfig))
                    {
                        toAddOrUpdate.Add(newConfig);
                    }
                }
                else
                {
                    toAddOrUpdate.Add(newConfig);
                }
            }

            var changing = toRemove.Concat(toAddOrUpdate.Select(c => c.PipelineRtEntityId))
                .Select(id => CreateByIdKey(tenantId, id)).ToHashSet();
            BeginChange(changing.Contains);

            logger.LogInformation(
                "Selective pipeline update for tenant {TenantId}. Total: {Total}, Unchanged: {Unchanged}, Changed/New: {Changed}, Removed: {Removed}",
                tenantId, pipelineConfigurations.Count,
                pipelineConfigurations.Count - toAddOrUpdate.Count,
                toAddOrUpdate.Count, toRemove.Count);

            // Unregister removed pipelines. A single trigger's StopAsync throwing must not abort
            // the whole selective update (AB#4761) — log and continue, mirroring the tolerant
            // unregister loop in RegisterPipelinesAsync. A stale registration left behind here is
            // replaced idempotently on the next re-registration.
            foreach (var pipelineId in toRemove)
            {
                logger.LogInformation("Removing pipeline {PipelineRtEntityId} for tenant {TenantId}",
                    pipelineId, tenantId);
                try
                {
                    await UnregisterPipelineCoreAsync(tenantId, pipelineId);
                }
                catch (Exception e)
                {
                    logger.LogWarning(e,
                        "Failed to stop removed pipeline {PipelineRtEntityId} (tenant {TenantId}); continuing selective update",
                        pipelineId, tenantId);
                }
            }

            // Unregister changed pipelines before re-registering
            foreach (var config in toAddOrUpdate)
            {
                if (IsRegistered(tenantId, config.PipelineRtEntityId))
                {
                    logger.LogInformation("Re-registering changed pipeline {PipelineRtEntityId} for tenant {TenantId}",
                        config.PipelineRtEntityId, tenantId);
                    // Same AB#4761 tolerance: a failed unregister must not abort the update. The
                    // subsequent re-registration replaces any surviving registration idempotently.
                    try
                    {
                        await UnregisterPipelineCoreAsync(tenantId, config.PipelineRtEntityId);
                    }
                    catch (Exception e)
                    {
                        logger.LogWarning(e,
                            "Failed to stop changed pipeline {PipelineRtEntityId} (tenant {TenantId}) before re-registration; continuing",
                            config.PipelineRtEntityId, tenantId);
                    }
                }
                else
                {
                    logger.LogInformation("Registering new pipeline {PipelineRtEntityId} for tenant {TenantId}",
                        config.PipelineRtEntityId, tenantId);
                }
            }

            // Register new/changed pipelines
            var success = true;
            foreach (var pipelineConfiguration in toAddOrUpdate)
            {
                success &= await TryRegisterPipelineCoreAsync(tenantId, pipelineConfiguration,
                    deploymentErrorMessages);
            }

            return success;
        }
        finally
        {
            ReleaseRegistryLock();
        }
    }

    private async Task<bool> TryRegisterPipelineCoreAsync(string tenantId,
        PipelineConfigurationDto pipelineConfiguration,
        List<DeploymentUpdateErrorMessageDto> deploymentErrorMessages)
    {
        try
        {
            await RegisterPipelineCoreAsync(tenantId, pipelineConfiguration);
            return true;
        }
        catch (PipelineSerializationException e)
        {
            deploymentErrorMessages.Add(new DeploymentUpdateErrorMessageDto
            {
                ErrorCategory = DeploymentErrorCategories.PipelineDeserializationError,
                PipelineRtEntityId = pipelineConfiguration.PipelineRtEntityId,
                DataFlowRtId = pipelineConfiguration.DataFlowRtId,
                ErrorMessage = e.GetDirectAndIndirectMessages()
            });
            return false;
        }
        catch (PipelineTriggerExecutionException e)
        {
            deploymentErrorMessages.Add(new DeploymentUpdateErrorMessageDto
            {
                ErrorCategory = DeploymentErrorCategories.PipelineTriggerExecutionError,
                PipelineRtEntityId = pipelineConfiguration.PipelineRtEntityId,
                DataFlowRtId = pipelineConfiguration.DataFlowRtId,
                ErrorMessage = e.GetDirectAndIndirectMessages()
            });
            return false;
        }
        catch (PipelineExecutionException e)
        {
            deploymentErrorMessages.Add(new DeploymentUpdateErrorMessageDto
            {
                ErrorCategory = DeploymentErrorCategories.PipelineInitializationError,
                PipelineRtEntityId = pipelineConfiguration.PipelineRtEntityId,
                DataFlowRtId = pipelineConfiguration.DataFlowRtId,
                ErrorMessage = e.GetDirectAndIndirectMessages()
            });
            return false;
        }
        catch (Exception e)
        {
            deploymentErrorMessages.Add(new DeploymentUpdateErrorMessageDto
            {
                ErrorCategory = DeploymentErrorCategories.Uncategorized,
                PipelineRtEntityId = pipelineConfiguration.PipelineRtEntityId,
                DataFlowRtId = pipelineConfiguration.DataFlowRtId,
                ErrorMessage = e.GetDirectAndIndirectMessages()
            });
            return false;
        }
    }

    /// <inheritdoc />
    public bool IsRegistered(string tenantId, RtEntityId pipelineRtEntityId)
    {
        return _pipelineRegistrationsById.ContainsKey(CreateByIdKey(tenantId, pipelineRtEntityId));
    }

    /// <inheritdoc />
#if !NETSTANDARD2_0
    public bool TryGetPipelineRegistration(string tenantId, RtEntityId pipelineRtEntityId,
        [NotNullWhen(true)] out PipelineRegistration? pipelineRegistration)
#else
    public bool TryGetPipelineRegistration(string tenantId, RtEntityId pipelineRtEntityId,
        out PipelineRegistration? pipelineRegistration)
#endif

    {
        return _pipelineRegistrationsById.TryGetValue(CreateByIdKey(tenantId, pipelineRtEntityId),
            out pipelineRegistration);
    }

    /// <inheritdoc />
    public bool TryGetRegistrationForStart(string tenantId, RtEntityId pipelineRtEntityId,
        [NotNullWhen(true)] out PipelineRegistration? pipelineRegistration)
    {
        var byIdKey = CreateByIdKey(tenantId, pipelineRtEntityId);
        lock (_startSync)
        {
            if (Volatile.Read(ref _announcedUpdates) > 0 || _isChanging?.Invoke(byIdKey) == true)
            {
                pipelineRegistration = null;
                return false;
            }

            return _pipelineRegistrationsById.TryGetValue(byIdKey, out pipelineRegistration);
        }
    }

    /// <summary>
    ///     Every registration of every tenant, as a snapshot - but only when the registry is settled: no registration,
    ///     update or unregistration runs right now, no pipeline failed to register, and the set of registrations has
    ///     not changed for <paramref name="settlePeriod" />. Used by <c>BufferData</c> to tell whether key-less edge
    ///     buffer chunks written before AB#11771 have exactly one possible owner on this adapter (AB#11771): a snapshot
    ///     taken while a batch registers pipeline by pipeline, or while a changed pipeline is unregistered before it
    ///     is registered again, may miss a pipeline and must not be used for that decision.
    /// </summary>
    internal bool TryGetSettledPipelineRegistrations(TimeSpan settlePeriod,
        [NotNullWhen(true)] out IReadOnlyCollection<PipelineRegistration>? registrations,
        [NotNullWhen(false)] out string? notSettledReason)
    {
        registrations = null;
        if (!_registryLock.Wait(0))
        {
            notSettledReason = "a pipeline registration or configuration update is running";
            return false;
        }

        try
        {
            if (!_failedRegistrations.IsEmpty)
            {
                notSettledReason = $"{_failedRegistrations.Count} pipeline registration(s) failed";
                return false;
            }

            var sinceLastChange = GetUtcNow() - _lastChangedAt;
            if (sinceLastChange < settlePeriod)
            {
                notSettledReason =
                    $"the pipeline registrations changed {sinceLastChange.TotalSeconds:0} s ago (settle period {settlePeriod.TotalSeconds:0} s)";
                return false;
            }

            registrations = _pipelineRegistrationsById.Values.ToList();
            notSettledReason = null;
            return true;
        }
        finally
        {
            _registryLock.Release();
        }
    }

    private DateTimeOffset GetUtcNow()
    {
        return GetTimeProvider().GetUtcNow();
    }

    private TimeProvider GetTimeProvider()
    {
        return serviceProvider.GetService(typeof(TimeProvider)) as TimeProvider ?? TimeProvider.System;
    }

    private void MarkChanged()
    {
        _lastChangedAt = GetUtcNow();
    }

    /// <inheritdoc />
    public IEnumerable<RtEntityId> GetRegisteredPipelines(string tenantId)
    {
        var normalizedTenantId = tenantId.NormalizeString();
        return _pipelineRegistrationsById
            .Where(kvp => kvp.Key.Item1 == normalizedTenantId)
            .Select(kvp => kvp.Key.Item2);
    }

    /// <summary>
    /// Computes a stable short fingerprint of the pipeline configurations so staleness of the
    /// materialized <see cref="GlobalConfiguration"/> is diagnosable from logs (AB#4559).
    /// </summary>
    private static string ComputeConfigurationFingerprint(IEnumerable<ConfigurationDto> configurations)
    {
        var builder = new StringBuilder();
        foreach (var configuration in configurations.OrderBy(c => c.ConfigurationRtId.ToString(),
                     StringComparer.Ordinal))
        {
            builder.Append(configuration.ConfigurationRtId).Append('|')
                .Append(configuration.ConfigurationName).Append('|')
                .Append(configuration.ConfigurationValue).Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))[..12];
    }

    /// <summary>
    /// Create a key for the pipeline execution item
    /// </summary>
    /// <param name="tenantId"></param>
    /// <param name="pipelineRtEntityId"></param>
    /// <returns></returns>
    // ReSharper disable once MemberCanBePrivate.Global
    private static Tuple<string, RtEntityId> CreateByIdKey(string tenantId, RtEntityId pipelineRtEntityId)
    {
        return new Tuple<string, RtEntityId>(tenantId.NormalizeString(), pipelineRtEntityId);
    }

    /// <summary>
    /// Create a key for the pipeline execution item by data flow id
    /// </summary>
    /// <param name="tenantId"></param>
    /// <param name="dataFlowRtId"></param>
    /// <returns></returns>
    private static Tuple<string, OctoObjectId> CreateDataFlowIdKey(string tenantId, OctoObjectId dataFlowRtId)
    {
        return new Tuple<string, OctoObjectId>(tenantId.NormalizeString(), dataFlowRtId);
    }
}
