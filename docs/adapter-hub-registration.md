---
description: "Adapter hub registration as the only reachable signal: readiness, recovery service, registration retry."
applies_to: src/Sdk.Adapters/{AdapterHub*,AdapterExecutionService,HostedAdapterExecutionService,AdapterBuilder}.cs
---

# Adapter hub registration is the only "reachable" signal

> **Two branches, one policy.** `AdapterHubRecoveryService` and the `ready`-tagged
> `AdapterHubReadinessHealthCheck` are wired in the `else` (dedicated) branch of the pool-member switch
> in `AdapterBuilder`/`WebAdapterBuilder`; a pool member gets their pool-hub counterparts instead (see
> `docs/pool-member-recovery.md`). 🔴 Never register `AdapterHubRegistration` on a member — it has no
> adapter-hub connection, so the check would keep every member un-ready.

A live SignalR connection is **not** the same as a usable adapter. Registration at the controller's
`adapterHub` is a hub invoke of its own, and it can fail while the connection is up. When it does,
the adapter is *deaf*: RabbitMQ data events and in-process triggers keep running, so pipelines it
already knows about still execute, but everything the controller has to **push** — configuration
updates, `DeployDataFlow`, HTTP-activator calls — goes nowhere. In production five of seven tenant
adapters sat like that for eleven hours behind `1/1 Running`, `/healthz/live` 200, `/healthz/ready`
200 and an adapter entity reading `DEPLOYED / RUNNING`. The only thing that said so out loud was a
deploy answering `has no live SignalR connection`.

`IAdapterHubRegistrationState` (`src/Sdk.Adapters/AdapterHubRegistrationState.cs`) is that missing
signal — a singleton written by `AdapterExecutionService` on every (re)registration and read by:

- **`AdapterHubReadinessHealthCheck`** — tagged `ready`, so it governs `/healthz/ready`. Healthy only
  while `IsRegistered && IAdapterHubClient.IsAlive`. Two softeners keep it off a hair trigger:
  `Adapter:HubReadinessGracePeriod` (5 min) keeps a pod that has **never** registered ready, so a
  controller that is still rolling out or a tenant that is not enabled yet never costs readiness; and
  `Adapter:HubReadinessProbeEnabled` turns the gating off entirely. The adapter chart pairs it with a
  generous `failureThreshold: 12` (2 min).
- **`AdapterHubRecoveryService`** — stops the host after `Adapter:HubRegistrationRecoveryTimeout`
  (15 min) without a registration, so the container restarts and re-registers. In production a restart
  repaired every deaf adapter with no configuration change; this automates exactly that.

🔴 **The readiness probe cannot do the restart.** Kubernetes restarts a container for **liveness**
only — readiness just removes it from the Service endpoints and shows `0/1`. And liveness must stay
independent of the hub (`/healthz/live` deliberately evaluates no check at all): gating it on the
controller would turn one controller outage into a fleet-wide restart storm. Hence the separate
recovery service rather than a re-pointed liveness probe.

🔴 **`AdapterHubRecoveryService` only arms after the first successful registration in the process**
(`HasEverRegistered`). An adapter that never registered may be waiting for a tenant that is not
enabled or a controller that was never deployed — restarting that in a loop repairs nothing and hides
the cause. That guard is what makes the automatic restart safe to default to on.

🔴 **`AdapterHubRecoveryService` stops the host by decision only, never by a failing check**.
An exception that escapes a `BackgroundService` stops the host too, so the service that
exists to restart an adapter after 15 minutes would restart it on the tick a check throws. Its timer
is independent of everything else, which means it also samples the hub client while a tenant update
(`PreUpdateTenantAsync`: stop, wait 5 s, start) has it stopped. `ISignalRClient.IsAlive` used to throw
`ObjectDisposedException` for that whole window, and roughly every sixth cache clear, CK model import
or blueprint install ended the adapter process. Two things hold now: `IsAlive` is a state query that
returns `false` for a stopped client (**octo-sdk**), and a connection state that cannot be read
counts as "not alive" — logged at Error, the outage clock runs, and the adapter restarts only after
the timeout. It is counted rather than skipped on purpose: skipping would let a read that fails for
good hide an unreachable adapter forever. The outage clock also keeps running across a deliberate
stop — a restart that never comes back from `PreUpdateTenantAsync` is exactly what the timeout is
for.

## Registered, but no messages arrive

The registration says nothing about the message broker. An adapter whose receive endpoints are down stays
registered, connected and `Online` at the controller, while no cron trigger and no execute-pipeline command
arrives. `MessageEndpointMonitor` (wired by `AddMessageEndpointMonitoring()` in both builders, for dedicated
adapters and pool members) covers that half:

- It samples the health check of the event hub (`masstransit-bus`, the name the check keeps for compatibility, AB#11755)
  every 5 s. An adapter whose event hub is not started is not judged; a start of the hub that failed is (the check
  reports `StartFailed` and `StartError` in its data).
- After 30 s without all endpoints receiving it logs **one** Error, `Adapter does not receive messages: {Reason}`,
  with the names of the endpoints, and one Info (`Adapter receives messages again after {Duration}`) at the end.
  Alerts match the Error text: keep it stable.
- The health check `AdapterMessageEndpoints` is tagged `ready` and reports **Degraded**.

⚠️ **The event hub's own check `EventHubEndpoints` is not enough.** It lists endpoints that gave up. A bus that is
stopped and started again while the broker is unreachable (`AdapterExecutionService` retries a failed startup
exactly that way) skips its endpoints without such a report, and the second start returns successfully.

🔴 **Degraded, never Unhealthy.** `/healthz/ready` keeps answering 200 (its body says `Degraded`). With 503, every
adapter rollout during a broker outage would fail and be rolled back, because the deployment waits for Ready, and
the HTTP triggers, which need no broker, would lose their Service endpoint.

🔴 **The monitor never stops the process.** The event hub reconnects the endpoints in the running process; a restart
on a broker outage would hit every adapter at once and end running pipelines.

A non-web adapter has no HTTP probe: there the state is visible in the log only, and the health file keeps
following the controller connection, because its probes may be liveness probes. A liveness probe of a non-web adapter uses the
heartbeat file instead, which does not depend on the controller (`docs/adapter-liveness.md`, AB#11759).

Tests: `Sdk.Common.Tests/Adapters/MessageEndpointMonitorTests`.

## Registration retry on the (re)connect path

`AdapterExecutionService.RegisterAtHubAsync` retries the register invoke `RegistrationMaxAttempts`
(3) times with a linear back-off (`RegistrationRetryBaseDelay`, 1 s × attempt), then rethrows so the
SignalR (re)connect loop keeps its own retry (swallowing it made the loop treat a failed
registration as success and exit). The observed failure is
`InvokeCoreAsync cannot be called if the connection is not active`: the register invoke races the
connection state right after `HubConnection.StartAsync` returned. On a fresh start the start loop's
next iteration papered over it; on a reconnect after a long outage that single throw was enough.

⚠️ **The pre-invoke wait can only use `IsAlive`, which is `State != Disconnected`** and therefore also
true while the connection is still *Connecting* — exactly the window that produces the exception. A
strict `IsConnected` would have to be added to `ISignalRClient` in **octo-sdk** and shipped as a
NuGet, so the actual wait for an active connection is the retry: the next attempt runs after the
back-off, by which time the connection has either finished connecting or is gone for good.

**No wait on a dead connection.** A connection that is *Disconnected* before an attempt, or after a failed
attempt, is handed back to the SignalR (re)connect loop at once (`AdapterException`, no retry in place): only that
loop can start a new connection, and it does so 1–4 s later. An earlier version waited up to 30 s per attempt for the
old connection to come back; after a controller restart or a tenant update, when the server had already dropped the
connection, three such attempts delayed the registration by 70–100 s. Worst case now: two in-place back-offs (1 s +
2 s) while the connection is alive, then the loop's delay of at most 4 s.

**Timeout per attempt: `Adapter:HubRegistrationTimeout`** (`OCTO_ADAPTER__HUBREGISTRATIONTIMEOUT`, a `TimeSpan`
such as `00:10:00`; default **5 minutes**, zero or negative falls back to the default; AB#11848). Each attempt waits
that long for the controller's answer (`RegisterInvokeTimeout`). The controller builds the adapter's configuration
pipeline by pipeline inside the register call, so the answer takes longer the more pipelines the adapter has; the
earlier fixed 90 s made adapters with about 17 pipelines time out on every attempt on a loaded controller.

**A timed-out attempt sends no new register call.** The controller keeps handling a call whose client-side wait ended,
and SignalR runs one call per client at a time, so a second call would only queue behind the first and make the
controller build the configuration twice. The next attempt waits for the answer of the call that is still running,
again up to the timeout; only when that call fails (or the connection drops) does an attempt send a new call. Worst
case on one connection: `RegistrationMaxAttempts` × the timeout (15 minutes by default) for one call, then the
failure goes back to the reconnect loop. A configuration push the controller sends while the call runs stays parked
and is applied after the call's answer.

Failed attempts log at **Error**, not Warn, on purpose: the adapter log carries WARN-level
`[Audit:DataPermissions.ReadViolation]` noise by the dozen per pipeline run and rotates the startup
log away within the hour, which is why this was missed twice.

Tests: `Sdk.Common.Tests/Adapters/AdapterExecutionServiceTests` (a reconnect whose first registration
throws ends registered; all attempts failing marks not-registered and rethrows; a dead connection is handed back
at once, also when it drops after a failed attempt; re-registration within 10 s after a controller restart with the
production back-off; the timeout default of 300 s and the configured value; after a timeout the next attempt waits for
the running call and sends a new one only after that call failed) and
`Sdk.Common.Tests/Adapters/AdapterHubRegistrationReadinessTests` (readiness matrix, recovery timing,
never-registered guard, and a connection state that cannot be read: it counts as an outage, the
service keeps sampling and restarts only after the timeout).

## A stop before the connection is up is a normal shutdown

When the host is stopped before `AdapterExecutionService.StartAsync` has connected — the stop is
requested before the start began, or lands while the SignalR client is still connecting —
`StartAsync` ends with the `OperationCanceledException` of its token, logs it at **Info**
(`Adapter start ended because the adapter is stopping`) and reports no failed deployment;
`HostedAdapterExecutionService` ends its start loop on it. Before AB#10402 that cancellation was
logged as `Error during initialization of adapter execution service` and sent to the controller as a
failed deployment. A cancellation without a stop request (its token not cancelled) is still a failed
initialization. A dedicated adapter without `Adapter:AdapterRtId` still logs `AdapterRtId is null` at
Error when its execution service gets to start: that is a configuration error, not a shutdown.

Tests: `Sdk.Common.Tests/Adapters/AdapterExecutionServiceTests` (stop before the start, stop while
connecting, cancellation without a stop request) and `Sdk.Common.Tests/Adapters/AdapterBuilderExitCodeTests`
(a configured adapter stopped right after the host started, and one stopped only after its execution
service began to connect to an unreachable hub, both log no ERROR).

## Registered, connected — and still deaf

A registration can succeed and still be lost on the controller: a tenant pre/post-update racing it
left the adapter in an orphaned cache instance (fixed controller-side). The adapter cannot detect
that on its own — `ReportAdapterMetricsAsync` is a `SendAsync`, so a server-side rejection never
arrives. The controller therefore detects it from the metrics samples and sends
`PreUpdateTenantAsync` to that connection — the existing "restart and register again" callback, so
nothing changes in this repo's contract. The one change here: `PreUpdateTenantAsync` marks the
registration state **not registered immediately**, not at the end of `StopAsync` (the shutdown may
take up to `AdapterShutdownTimeout`), so readiness and the watchdog never report "registered" for a
process the controller has already written off. Test:
`AdapterExecutionServiceTests.PreUpdateTenantAsync_MarksNotRegisteredBeforeTheShutdownCompletes`.

## Offline start: running without the controller

`Adapter:OfflineStartEnabled` (default off) lets a **dedicated** adapter start without the communication
controller, the identity service and the name service. It needs `Adapter:OfflineConfigurationFilePath`, a file on
storage that survives a restart, and `Adapter:OfflineConfigurationKeyFilePath`, the key file of a mounted secret
(see `docs/adapter-hub-authentication.md`); without either the start is refused. On a pool member the switch is
ignored with a warning. With the switch off none of the services below is registered, and every path in
`AdapterExecutionService` checks for the store, so the behaviour is the one described above.

- **Store** (`IAdapterConfigurationStore`, `FileAdapterConfigurationStore`): after every applied registration and
  configuration update the configuration is written to a new file, flushed and renamed over the old one, mode `0600`.
  A failed write keeps the old file and never fails the deployment. A file of another adapter or tenant, a newer
  format or a corrupt file is not used (one warning, never its content).
- **Encryption**: the file (format 2) is a JSON envelope `{ formatVersion, nonce, tag, ciphertext }`; the
  configuration, secrets included, is encrypted with AES-256-GCM under the 32-byte key of the key file (raw or
  base64), with a new random nonce per write. The identity of the adapter (tenant, rtId, CK type) is the associated
  data, so the file of another adapter does not decrypt. A copy of the file without the key reveals no part of the
  configuration. The key is read on every load and save: after a rotation the old file no longer decrypts (one
  warning) and the next registration writes it with the new key. A clear-text file of format 1 (earlier versions) is
  not used and is replaced by the next registration.
- **Safe defaults**: with the switch on, `Adapter:HubReadinessProbeEnabled` and `Adapter:HubRegistrationRecoveryEnabled`
  default to false (`OfflineStartAdapterOptionsDefaults`, a post-configure step); a value configured explicitly still
  wins. With the switch off both keep their default true.
- **Readiness**: the health check `AdapterOfflineReadiness` (tag `ready`, never `live`) is healthy when the
  pipelines are registered (the adapter is started from the stored configuration or after a registration) and the
  durable entry store can be written (`IDurableEntryStore.CheckWritable`). It does not depend on the controller. A failed open
  of the store (volume not mounted yet, file still locked by the previous process) is tried again on the next check,
  so readiness recovers without a restart. The check proves the store writable, not persistent: set
  `DurableEntryStore:FilePath` to a file on a persistent volume, as `Adapter:OfflineConfigurationFilePath`; the default
  path lies in the container's writable layer and survives only a restart of the process, not of the container.
- **Start**: with a stored configuration, `AdapterExecutionService` starts the adapter from it under the
  configuration update lock **before** the hub client starts. The first registration later does not shut down and
  start again: it applies the returned configuration with the selective pipeline update, so unchanged pipelines keep
  running. Without a stored configuration the first start waits for the registration as before.
- **Reconnect**: with the switch on, a reconnect applies the configuration the registration returns (instead of
  relying on the push, which the controller does not send when no pipeline is deployed any more).
- **Outgoing login**: with a stored configuration, `AdapterAccessTokenService` takes its first token in the
  background, so an unreachable identity service does not hold the start; the hub connection uses the token once it
  arrives. Without one it waits as before.
- **Name check**: in edge mode `DatastoreHostPreflight` neither reads nor checks the central database hosts
  (`System:DatabaseHost`, the stream data host); it checks only `Adapter:BrokerHost`, once. With a stored
  configuration the check runs in the background and only warns; without one it refuses the start as before. The edge
  host packages (`Sdk.Adapters`, `Sdk.Pipeline`, `Sdk.Common.Web`) pull in no MongoDB, CrateDB, runtime engine or
  repository package (`EdgeHostDependencyTests`): an edge adapter reaches central data only through public endpoints.
- **Message bus**: `AdapterEventHubStarter` (registered by `AdapterBuilder` and `WebAdapterBuilder` with `TryAdd`)
  starts the bus in the background with the switch on, so an unreachable broker does not hold the start of the
  pipelines; a failed start is logged and only the bus triggers and nodes are without it until the adapter restarts,
  and a stop cancels a pending start. With the switch off its start waits for the bus as before. An adapter service
  calls it instead of `IEventHubControl.StartAsync`/`StopAsync`. Tests: `AdapterEventHubStarterTests`.
- **Execution reports**: `BackgroundPipelineExecutionReporter` queues the reports of a run and sends them in the
  background, so a run never waits for the hub connection lock (see `docs/trigger-status-reporting.md`).

The adapter registers again by itself when the controller returns: the hub client keeps retrying its start, and the
registration path above applies the differences, without waiting on the dead connection (see "No wait on a dead
connection"). `AdapterHubRecoveryService` stops the host only in a process that has registered once; with the switch
on it and the hub readiness probe are off by default (safe defaults above), otherwise a long outage costs one restart
and turns the adapter not ready. Tests: `AdapterOfflineStartTests` (store, encryption, the four default combinations,
readiness, name check, start and reconnect), `EdgeHostDependencyTests`, and `AdapterOfflineRestartTests`
(integration, a real `AdapterBuilder` host: with controller, identity and broker unreachable by a name that does not
resolve, a refused connection and a connection that times out, ready and the first local pipeline call within 5 s;
with the switch off the adapter waits for its registration).
