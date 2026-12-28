using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Sdk.Common.Adapters;

/// <summary>
///     Represents the adapter options
/// </summary>
public class AdapterOptions
{
    /// <summary>
    ///     The <see cref="DedicatedTenantId" /> the constructor applies when nothing configured one.
    ///     Callers that have to tell "configured" from "defaulted" apart compare against this —
    ///     <c>ConfigureLegacyAdapterTenantId</c> so the deprecated key still wins over it, and
    ///     <c>ConfigurePoolMemberAdapterTenantId</c> so it does not warn about a value no operator set.
    /// </summary>
    public const string UnconfiguredTenantDefault = "meshTest";

    /// <summary>
    ///     Constructor
    /// </summary>
    public AdapterOptions()
    {
        // Unchanged default: increment 3 is a behaviour-preserving refactor, and this value
        // is what every local development setup relies on. It is a trap of its own — a
        // misconfigured adapter silently acts as "meshTest" rather than failing — but
        // changing it is a behaviour change and belongs to its own work item.
        DedicatedTenantId = UnconfiguredTenantDefault;
        CommunicationControllerServicesUri = "https://localhost:5015";
        BrokerHost = "localhost";
        BrokerVirtualHost = "/";
        BrokerPort = 5672;
        BrokerUsername = "guest";
        BrokerPassword = "guest";
        AdapterCkTypeId = "System.Communication/Adapter";
        NlogConfigPath = "nlog.config";
    }

    /// <summary>
    ///     Gets or sets the prefix for the OctoMesh installation instance.
    /// </summary>
    public string? InstancePrefix { get; set; }

    /// <summary>
    ///     Gets or sets the adapter id
    /// </summary>
    public string? AdapterRtId { get; set; }
    
    /// <summary>
    ///     Gets or sets the adapter ck id
    /// </summary>
    public string? AdapterCkTypeId { get; set; }

    /// <summary>
    ///     The single tenant a <b>dedicated</b> adapter is pinned to — the tenant whose
    ///     <c>/{tenantId}/adapterHub</c> route it connects on and whose name goes into
    ///     <c>acr_values</c> on its own token.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         🔴 <b>This replaced <c>TenantId</c>, which was DELETED rather than renamed in place,
    ///         and the new name is doing real work</b> (AB#4924, increment 3). A property called
    ///         <c>TenantId</c> on a process-wide options object reads like "the tenant", so any
    ///         service or node could reach for it instead of the tenant of the work item it was
    ///         actually running — and on a shared pool member that answer would be another tenant's,
    ///         while looking entirely plausible in a log. Deleting the property turned every such
    ///         read into a compile error; this name makes the remaining ones say what they mean.
    ///     </para>
    ///     <para>
    ///         Use it ONLY for connection-level concerns that genuinely belong to the process: the
    ///         hub route, the adapter's own credential, its own unregister-on-shutdown. Anything on
    ///         the execution path must use <c>IEtlContext.TenantId</c> inside a node, or
    ///         <c>IAdapterTenantScope</c> in the services around the node layer. It is null on a
    ///         pool member, which has no tenant of its own — so a mistaken read fails loudly instead
    ///         of returning somebody else's tenant.
    ///     </para>
    ///     <para>
    ///         🔴 <b>That last sentence was a claim, not a fact, until <c>ConfigurePoolMemberAdapterTenantId</c>
    ///         made it one.</b> The constructor default below reaches a pool member like any other
    ///         process, so an unconfigured member carried <c>"meshTest"</c> and one configured per the
    ///         old runbook carried the <b>lending</b> tenant — while executing a borrower's pipeline.
    ///         Whatever else changes here, the invariant that has to survive is that a member's value
    ///         is null.
    ///     </para>
    ///     <para>
    ///         ⚠️ The legacy environment key <c>OCTO_ADAPTER__TENANTID</c> is still bound, for one
    ///         release, with a deprecation warning — eight Helm charts set it and renaming the key
    ///         without a window would take the adapter fleet down on upgrade. See
    ///         <c>ConfigureLegacyAdapterTenantId</c>.
    ///     </para>
    /// </remarks>
    public string? DedicatedTenantId { get; set; }

    /// <summary>
    ///     Gets or sets the communication controller services uri
    /// </summary>
    public string? CommunicationControllerServicesUri { get; set; }

    /// <summary>
    ///     Base URI of the asset repository services (AB#9563), e.g. <c>https://assets.example.com/</c>; the adapter calls the
    ///     CK methods of <c>System.Communication</c> through its GraphQL endpoint
    ///     (<c>{AssetRepositoryServicesUri}tenants/{tenantId}/GraphQL</c>). Optional and without default
    ///     (env <c>OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI</c>).
    /// </summary>
    /// <remarks>
    ///     🔴 <b>Unset is a supported state.</b> While it is empty, the mesh adapter's <c>DeployPipeline@1</c> node keeps the
    ///     REST call of the communication controller exactly as before; once it is set for an adapter, that adapter deploys
    ///     through the CK method <c>System.Communication/Pipeline.Deploy-1</c>. The switch is per adapter, there is no
    ///     global flag. The communication operator renders the value from the cluster's asset repository URL.
    /// </remarks>
    public string? AssetRepositoryServicesUri { get; set; }

    /// <summary>
    ///     Gets or sets a value indicating whether the adapter should ignore certificate validation
    /// </summary>
    public bool IgnoreCertificateValidation { get; set; }

    /// <summary>
    ///     Public issuer URI of the identity service the adapter authenticates its own
    ///     <c>/{tenantId}/adapterHub</c> connection against (AB#5072). OIDC discovery runs against
    ///     it, so it must be the address the identity service itself issues tokens under — not a
    ///     cluster-internal service name whose discovery document would advertise a different issuer
    ///     than the communication controller validates.
    /// </summary>
    /// <remarks>
    ///     ⚠️ On <c>octo-mesh-adapter</c> this is a second key next to
    ///     <c>Adapter:AuthorityUrl</c> (<c>MeshAdapterConfiguration.AuthorityUrl</c>), which binds
    ///     the same configuration section and names the same identity service — but for the
    ///     <b>inbound</b> direction (the issuer secured <c>FromHttpRequest@2</c> routes accept). That
    ///     type lives in the adapter repository and is unknown to this SDK, and adapters without it
    ///     (Loxone, Modbus, Zenon, the simulation plug) still need an issuer here, so the outbound
    ///     credential carries its own key. They normally hold the same value.
    /// </remarks>
    public string? IssuerUri { get; set; }

    /// <summary>
    ///     Client id of the confidential OAuth client representing this adapter (AB#5072). When
    ///     empty, no token is acquired and the adapter connects to the controller's adapter hub
    ///     unauthenticated — exactly as every adapter in the estate does today.
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>
    ///     Client secret for <see cref="ClientId" />. Supply it through a
    ///     <c>secretKeyRef</c>-backed environment variable the same way
    ///     <c>OCTO_ADAPTER__BROKERPASSWORD</c> is supplied — never as a literal in a values file.
    ///     The SDK never writes it to any log, not even truncated.
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>
    ///     Issuer values accepted in the identity service's discovery document in addition to
    ///     <see cref="IssuerUri" /> (AB#5081). Empty by default, i.e. the document's <c>issuer</c>
    ///     must equal the address the adapter was pointed at.
    /// </summary>
    /// <remarks>
    ///     Bound from the same <c>Adapter:AdditionalValidIssuers</c> key the inbound direction
    ///     already uses (<c>OCTO_ADAPTER__ADDITIONALVALIDISSUERS__0</c>), on purpose: it is the same
    ///     fact about the deployment — "this identity service is also known under these names" —
    ///     and an adapter that needs it for the tokens it accepts needs it for the token it fetches.
    ///     Sharing the key means a split-horizon installation that already works inbound needs no
    ///     new setting to work outbound.
    ///     <para>
    ///         The case it exists for: an adapter in a container reaching the host's identity service
    ///         as <c>https://mac.local:5003</c> while that service advertises
    ///         <c>https://localhost:5003/</c>. Without it, discovery fails with "Issuer name does not
    ///         match authority" and no token is ever acquired.
    ///     </para>
    /// </remarks>
    public string[] AdditionalValidIssuers { get; set; } = [];

    /// <summary>
    ///     Whether enough is configured to attempt a token request at all (AB#5072).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The secret is deliberately not part of the check — a public client has none, and a
    ///         confidential client with a missing secret must fail loudly at the token endpoint
    ///         rather than silently degrade to an anonymous connection that looks healthy until the
    ///         adapter-hub gate (AB#5063) is armed.
    ///     </para>
    ///     <para>
    ///         🔴 <b>Unconfigured is a supported state and must stay one.</b> Every adapter in the
    ///         estate runs without these keys today; a hard requirement here would take the whole
    ///         fleet down on upgrade. <see cref="DedicatedTenantId" /> is not part of the check either: it
    ///         always carries a value (the adapter cannot address its own hub route without one) and
    ///         gating on it would only hide a misconfiguration behind an anonymous connection.
    ///     </para>
    /// </remarks>
    public bool IsEnabled => !string.IsNullOrWhiteSpace(IssuerUri) && !string.IsNullOrWhiteSpace(ClientId);

    /// <summary>
    ///     When true (the default), the adapter eagerly warms the tenant's CK model cache right
    ///     after startup instead of paying the model load on the first pipeline execution
    ///     (AB#4920, on-demand lifecycle Epic AB#4914 — after a wake from 0 replicas the first
    ///     request would otherwise carry the full model-load latency). The warm-up runs in the
    ///     background and never blocks startup or readiness; set to false to restore the pure
    ///     lazy-load behaviour (env <c>OCTO_ADAPTER__EAGERCKMODELLOAD=false</c>).
    /// </summary>
    public bool EagerCkModelLoad { get; set; } = true;

    /// <summary>
    ///     Gets or sets the RabbitMQ broker host name
    /// </summary>
    public string BrokerHost { get; set; }

    /// <summary>
    ///     Gets or sets the RabbitMQ broker virtual host
    /// </summary>
    public string BrokerVirtualHost { get; set; }

    /// <summary>
    ///     Gets or sets the RabbitMQ broker port
    /// </summary>
    public ushort BrokerPort { get; set; }

    /// <summary>
    ///     Gets or sets the RabbitMQ broker username
    /// </summary>
    public string? BrokerUsername { get; set; }

    /// <summary>
    ///     Gets or sets the RabbitMQ broker password
    /// </summary>
    public string? BrokerPassword { get; set; }
    
    /// <summary>
    ///    Gets or sets the NLog configuration file
    /// </summary>
    public string NlogConfigPath { get; set; }

    /// <summary>
    ///     Minimum log level for the adapter, applied centrally by the SDK adapter host so every
    ///     adapter shares the same default (Information) instead of the per-repo nlog.config
    ///     <c>minlevel="Debug"</c>. The host wires NLog with <c>RemoveLoggerFactoryFilter = false</c>
    ///     so this Microsoft.Extensions.Logging level actually governs NLog output. Override per
    ///     deployment via <c>OCTO_ADAPTER__MINIMUMLOGLEVEL=Debug</c> (no image rebuild needed) when
    ///     you need verbose troubleshooting.
    /// </summary>
    public LogLevel MinimumLogLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Defines if the adapter should run as hosted service or be started manually (e.g only when a client connects)
    /// </summary>
    public bool UseHostedService { get; set; } = true;

    /// <summary>
    ///     Enables periodic publishing of CPU / memory / thread snapshots to the communication
    ///     controller (used to drive the UI sparklines). Defaults to true. Set to false on
    ///     resource-constrained edge adapters to suppress the sampler.
    /// </summary>
    public bool MetricsSamplingEnabled { get; set; } = true;

    /// <summary>
    ///     Sampling interval in seconds for the adapter metrics sampler. Clamped to
    ///     at least 1 second; very large values reduce sparkline resolution. Defaults to 10.
    /// </summary>
    public int MetricsSamplingIntervalSeconds { get; set; } = 10;

    /// <summary>
    ///     Enables <see cref="AdapterLivenessHeartbeatService" /> on a non-web adapter (AB#11759): the heartbeat file
    ///     <see cref="LivenessHeartbeatFilePath" /> is rewritten every <see cref="LivenessHeartbeatInterval" />,
    ///     independent of the communication controller, so an exec liveness probe can restart a frozen process.
    ///     Defaults to true. Environment variable <c>OCTO_ADAPTER__LIVENESSHEARTBEATENABLED</c>.
    /// </summary>
    public bool LivenessHeartbeatEnabled { get; set; } = true;

    /// <summary>
    ///     Path of the liveness heartbeat file. Defaults to <c>/tmp/adapter-alive</c>
    ///     (<see cref="AdapterLivenessHeartbeatService.DefaultHeartbeatFilePath" />); a chart that changes it must
    ///     probe the same path.
    /// </summary>
    public string? LivenessHeartbeatFilePath { get; set; } = AdapterLivenessHeartbeatService.DefaultHeartbeatFilePath;

    /// <summary>
    ///     How often the liveness heartbeat file is rewritten. Defaults to 10 seconds; keep it well below the probe's
    ///     maximum file age (charts default to 120 seconds).
    /// </summary>
    public TimeSpan LivenessHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Makes <c>/healthz/ready</c> report the adapter hub registration (AB#5409). An adapter the
    ///     communication controller cannot reach is not ready: configuration updates, data flow
    ///     deploys and HTTP-activator calls all go nowhere. Defaults to true; set to false only where
    ///     an adapter must keep answering ready without a controller connection.
    /// </summary>
    public bool HubReadinessProbeEnabled { get; set; } = true;

    /// <summary>
    ///     How long after process start an adapter that has not registered at the adapter hub yet
    ///     still reports ready. Covers the first connect, the token acquisition and a controller that
    ///     is itself still rolling out, so a fresh pod is never taken out of service before it had a
    ///     chance to register. Defaults to 5 minutes.
    /// </summary>
    public TimeSpan HubReadinessGracePeriod { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     Enables <see cref="AdapterHubRecoveryService" />: an adapter that lost its hub
    ///     registration and does not get it back within
    ///     <see cref="HubRegistrationRecoveryTimeout" /> stops itself so the container restarts
    ///     (AB#5409 — a restart repaired every deaf adapter on prod-1, with no configuration change).
    ///     Only ever arms after a first successful registration in the same process. Defaults to true.
    /// </summary>
    public bool HubRegistrationRecoveryEnabled { get; set; } = true;

    /// <summary>
    ///     How long an adapter that <i>was</i> registered may stay unregistered before it restarts
    ///     itself. Deliberately generous — far longer than any reconnect the SignalR client performs
    ///     on its own — so a short controller rollout never costs a restart. Defaults to 15 minutes.
    /// </summary>
    public TimeSpan HubRegistrationRecoveryTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    ///     Default of <see cref="HubRegistrationTimeout" />: 5 minutes.
    /// </summary>
    public static readonly TimeSpan DefaultHubRegistrationTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     How long one registration attempt at the adapter hub waits for the communication controller's answer
    ///     (AB#11848). The controller builds the adapter's configuration pipeline by pipeline while it handles the
    ///     register call, so the answer of an adapter with many pipelines takes longer; with the earlier fixed bound of
    ///     90 seconds, adapters with about 17 pipelines timed out on every attempt on a loaded controller. Defaults to
    ///     5 minutes (<see cref="DefaultHubRegistrationTimeout" />); zero or a negative value falls back to the default.
    ///     Environment variable <c>OCTO_ADAPTER__HUBREGISTRATIONTIMEOUT</c> (a <see cref="TimeSpan" />, e.g.
    ///     <c>00:10:00</c>).
    /// </summary>
    /// <remarks>
    ///     A timed-out attempt does not send a new register call: the controller keeps handling the first one, and a
    ///     second call on the same connection would only queue behind it. The next attempt waits for the answer of the
    ///     call that is still running, up to this timeout again (see <c>docs/adapter-hub-registration.md</c>).
    /// </remarks>
    public TimeSpan HubRegistrationTimeout { get; set; } = DefaultHubRegistrationTimeout;

    /// <summary>
    ///     Lets a dedicated adapter start without the communication controller: it stores the last configuration it
    ///     applied in <see cref="OfflineConfigurationFilePath" />, starts its pipelines from that file and connects in the
    ///     background; the first registration applies only the differences. Defaults to false. Environment variable
    ///     <c>OCTO_ADAPTER__OFFLINESTARTENABLED</c>. Ignored on a pool member.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The stored file is encrypted (AES-256-GCM) with the key in <see cref="OfflineConfigurationKeyFilePath" />,
    ///         because the controller delivers the pipeline configurations with their credentials. A copy of the file
    ///         without the key reveals none of them. The file is readable and writable by the owner only.
    ///     </para>
    ///     <para>
    ///         <b>Safe defaults</b>: with this option on, <see cref="HubReadinessProbeEnabled" /> and
    ///         <see cref="HubRegistrationRecoveryEnabled" /> default to false (otherwise the adapter turns not ready while
    ///         the controller is away, or restarts itself after a long outage); a value configured explicitly still wins.
    ///         Readiness then means: the pipelines are registered and the durable entry store can be written.
    ///     </para>
    ///     <para>
    ///         In this mode the adapter neither reads nor checks <c>System:DatabaseHost</c>: an edge adapter never touches
    ///         a central database.
    ///     </para>
    /// </remarks>
    public bool OfflineStartEnabled { get; set; }

    /// <summary>
    ///     File that keeps the last applied configuration for <see cref="OfflineStartEnabled" />, encrypted. Required when
    ///     that option is on, and it has to lie on storage that survives a restart of the container. Environment variable
    ///     <c>OCTO_ADAPTER__OFFLINECONFIGURATIONFILEPATH</c>.
    /// </summary>
    public string? OfflineConfigurationFilePath { get; set; }

    /// <summary>
    ///     Key file for the encryption of <see cref="OfflineConfigurationFilePath" />: exactly 32 random bytes, raw or as
    ///     base64 text, from a mounted secret (never from the volume that holds the configuration file). Required when
    ///     <see cref="OfflineStartEnabled" /> is on. Environment variable <c>OCTO_ADAPTER__OFFLINECONFIGURATIONKEYFILEPATH</c>.
    /// </summary>
    public string? OfflineConfigurationKeyFilePath { get; set; }
}
