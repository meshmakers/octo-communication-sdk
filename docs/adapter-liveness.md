---
description: "Liveness heartbeat of a non-web adapter: a file rewritten every 10 s, independent of the hub, that an exec probe checks by age, so a frozen process is restarted."
applies_to: src/Sdk.Adapters/{AdapterLivenessHeartbeatService,AdapterBuilder,AdapterOptions}.cs
---

# Adapter liveness heartbeat (AB#11759)

A non-web adapter (`AdapterBuilder`, e.g. the Modbus plug) has no HTTP endpoint for a liveness probe.
`AdapterLivenessHeartbeatService` (`src/Sdk.Adapters/AdapterLivenessHeartbeatService.cs`) gives it one from outside the
process: it writes the file `Adapter:LivenessHeartbeatFilePath` (default `/tmp/adapter-alive`) once when the host starts
its services and then every `Adapter:LivenessHeartbeatInterval` (default 10 s) from a thread-pool timer. The content is
the UTC time; the probe reads only the file's **modification time**. On a normal stop the file is deleted.

| Option | Default | Environment variable |
|--------|---------|----------------------|
| `Adapter:LivenessHeartbeatEnabled` | `true` | `OCTO_ADAPTER__LIVENESSHEARTBEATENABLED` |
| `Adapter:LivenessHeartbeatFilePath` | `/tmp/adapter-alive` | `OCTO_ADAPTER__LIVENESSHEARTBEATFILEPATH` |
| `Adapter:LivenessHeartbeatInterval` | `00:00:10` (at least 10 ms) | `OCTO_ADAPTER__LIVENESSHEARTBEATINTERVAL` |

## Why

On an edge adapter a garbage collection hit a fatal runtime error (the GC thread failed to send the activation signal
to another thread, `PROCAbort`). `abort()` did not end the process, because dotnet ran as PID 1 of its container and the
kernel drops default-action signals an init process sends to itself. The thread spun on the last-resort instruction of
`abort()` for hours, every managed thread stayed frozen: no logs, no hub pings, no pipelines, and no in-process watchdog
(`HubRegistrationRecoveryService`) could react. The existing health file `/tmp/adapter-healthy` stayed on disk.

🔴 **Independent of the communication controller.** `AdapterHealthFileService` (`/tmp/adapter-healthy`) follows the hub
connection; a liveness probe on it would restart an edge adapter that runs its pipelines offline
(`Adapter:OfflineStartEnabled`). The heartbeat only says "the runtime still runs managed code".

🔴 **Registered first.** `AdapterBuilder` inserts it at index 0 of the service collection, before `DatastoreHostPreflight`
and before hosted services the adapter's own `configureServices` delegate registered: hosted services start in
registration order (so the file exists while the token service, the hub connect and the offline start run) and stop in
reverse (so it is removed last). Pool members get it too.

A failing write (read-only `/tmp`) is logged once per outage as a warning and does not stop the adapter; the probe
then restarts the container, which is the intended outcome. The thread-pool timer also stops when the thread pool is
starved, which a probe limit of 120 s tolerates for ordinary load peaks.

## Probe (charts)

The adapter charts (e.g. `octo-plug-modbus` `octo-modbus-plug`, `octo-modbus-socket`) add an exec `startupProbe` and
`livenessProbe` that fail when the file is missing or older than the limit (default 120 s):

```sh
f=/tmp/adapter-alive; [ -f "$f" ] && [ $(( $(date +%s) - $(stat -c %Y "$f") )) -lt 120 ]
```

and run the pod with `shareProcessNamespace: true`, so the pause container is PID 1, the adapter is not, and a runtime
`abort()` really ends the container. Images built before this SDK version do not write the file: deploy them with
`liveness.enabled=false`.

The mesh adapter (`WebAdapterBuilder`) does not need the file: its HTTP `/healthz/live` probe also fails when the runtime
is frozen.

Tests: `Sdk.Common.Tests/Adapters/AdapterLivenessHeartbeatServiceTests`.
