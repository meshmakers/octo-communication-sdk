# Changelog

Notable changes of the OctoMesh communication SDK. Versions are set by the release pipeline; entries
collect under `Unreleased` until the next communication release train.

## [Unreleased]

### Security

- AB#10113: a run could report the result (`OutputData`) of another run. A run now only reports a result that it wrote
  itself; it is kept in `IEtlContext.PipelineExecutionResult`, which belongs to the run. A result that the run set before
  `Fail@1` is still reported. Results that are already stored are not corrected.
  **Breaking change:** the constant `SetPipelineExecutionResultNode.ExecutionResultPropertyKey` is removed. Read
  `etlContext.PipelineExecutionResult` instead of `etlContext.Properties[SetPipelineExecutionResultNode.ExecutionResultPropertyKey]`.
  A class that implements `IEtlContext` itself needs the new property; one that derives from `DefaultEtlContext` has it. A
  FakeItEasy fake returns an empty string for it until it is set to null. Every adapter has to be rebuilt to get the fix;
  adapters that use `Sdk.MeshAdapter` need both new packages.
  **Limitation (AB#11914):** `SetPipelineExecutionResult@1` is not supported inside `BufferData@1`.

### Fixed

- AB#11916: a data point with a text field named `_type` at its top level (in upper or lower case) is delivered by
  `BufferData@1`. Before, neither that data point nor any other of its chunk was sent, and in a chunk above 1000 data
  points the first ones were sent again with every flush. The edge buffer now gives the field name `_type` no meaning
  of its own. The file format is unchanged: existing buffer files are read as before, and a chunk that is held back for
  this reason is sent with the first flush after the update. The durable entry store was not affected. Not changed: a data
  point with a field `_Id`, `_ID` or `_iD` at its top level is still not stored, and two names that differ only in upper
  and lower case still become one field.

- AB#11912: two edge buffers in one process no longer lose data points right after the start. LiteDB maps a stored type
  on its first use, and a second thread could use that mapping while it was incomplete: a data point was then stored
  without its data or with a wrong key, and its whole chunk could not be sent. The edge buffer now maps its types
  completely before it opens a database, in a mapper of its own. An adapter has one buffer; no loss was measured there.
  The file format is unchanged and existing buffer files are read as before, but a chunk that was already damaged this way
  is not repaired.

- AB#11896: an adapter goes on after a full disk. Before, a failed write of the edge buffer (`BufferData@1`) could end the
  process later, although the disk had space again, and the durable entry store refused every write until a restart. The
  database is now given up after an I/O error and opened again on the next call; what was stored before is kept. A flush
  that fails on a full disk leaves its chunk open for further data. A data point that the edge buffer could not write is
  still dropped with an error in the log. Each time a database is given up, a warning is logged. When LiteDB
  leaves a file open after the failure, the adapter forces a garbage collection to close it, at most once per 10 seconds;
  writes work about 10 seconds after the disk has space again at the latest, or about 20 seconds when several local
  databases failed. Deleting a chunk now also
  deletes the LiteDB log file that a full disk can leave beside it.

- AB#11899: a run that worked is no longer reported as failed with `execution '...' not found` when many runs of its
  pipeline end at the same time. The registration kept ten runs and dropped the oldest ended one, also when its caller had
  not fetched its end yet; an HTTP caller or a caller that waits for the result got an error for it. An ended run is now
  kept until its end is fetched, at most about five minutes, and a failed run is removed then as well.

- AB#11890: a pipeline data event that arrives while its pipeline is deployed again is no longer acknowledged without a
  run. The registry now stops the triggers of a pipeline before it removes the pipeline, and registers the new one before
  its triggers start, so what a trigger accepts in between runs with the old or the new definition. An event that meets no
  pipeline all the same goes back to its queue. If the broker does not confirm that, a failed execution is reported and
  the event ends in the error queue. HTTP requests and manual runs that were accepted before their trigger stopped run as
  well; a request that comes later gets a 404 until the new route is there.

- AB#11885: a run whose pipeline is deployed again or removed while it works ends properly. It now keeps the registration it
  was started with until its end; before, the end looked for the pipeline in the registry, the HTTP caller got an empty 200
  or an error, and the execution stayed `Running`. A trigger context of an adapter's own uses `KeepRegistrationOfRun`,
  `FindRegistrationOfRun` and `ForgetRegistrationOfRun` of `TriggerContext`.

- AB#11848: adapters with many pipelines register at the adapter hub again. The wait for the controller's answer to the
  register call is now the adapter option `Adapter:HubRegistrationTimeout` (`OCTO_ADAPTER__HUBREGISTRATIONTIMEOUT`)
  with a default of 5 minutes instead of a fixed 90 seconds, which adapters with about 17 pipelines exceeded on every
  attempt. After a timeout the next attempt waits for the answer of the call that is still running on the controller
  instead of sending a new call that would queue behind it.

- AB#11849: an adapter run through the background service watch no longer hangs in about one of 25 normal shutdowns
  of `WebAdapterBuilder` (`RunAsync`): the watch waited for its own continuation on the thread that was completing it.
  A background service that faults or cancels itself before the host has started now also fails the run naming the
  service and the reason, instead of ending with the host's raw exception.

- AB#9580: the `Math@1` node (operation `Round`, both rounding modes) gives the same results on .NET 11 as before. .NET 11
  rounds the exact binary value in `Math.Round(double, int)` (2.675 became 2.67) and converts the exact binary value in
  `(decimal)double` (1.005 stayed 1.00499999... for `HalfUp`); the node now scales, rounds to even and scales back as
  .NET 10 did, and converts with 15 significant digits for `HalfUp` (both through `LegacyNumeric` of mm-common). NaN, Infinity and values of 1e16 or more stay unchanged
  for `ToEven`; `HalfUp` still skips them with a warning; more than 15 places for `ToEven` still fails.

- AB#9580: on .NET 11 a background service failure now ends the host with a non-zero exit code, also for a hosted service
  the adapter's background service watch cannot see: the .NET 11 host stops itself on the exception and rethrows it from
  `StopAsync`, where .NET 10 swallowed it. This is the behaviour the watch exists for and what Kubernetes needs to restart the pod.

- Two `BufferData@1` pipelines on one adapter no longer mix or lose their data (AB#11771). Before, the adapter had one
  flush queue and one shared open buffer chunk: only the pipeline registered last was flushed (a re-registration,
  configuration update or debug toggle moved the flush to the other one), and its flush sent the other pipeline's
  buffered items through its own transformations and then deleted them. Now every chunk carries a buffer key (tenant
  and pipeline id), every key has its own open chunk and its own flush schedule, all due flushes run on every tick, and
  scheduling a key again replaces only that key and keeps its last flush time. Buffer files written before the fix
  (chunks without a key) stay readable: they are flushed by the adapter's only `BufferData` pipeline; with several
  `BufferData` pipelines they stay on disk untouched and each flush logs a warning until only one runs. The adapter
  hands them over only when its pipeline registrations are settled (no registration running, none failed, unchanged
  for two minutes) and the buffer holds no chunk of another pipeline, so a flush during a part-filled registration
  cannot take them. Chunks of a pipeline that no longer runs (deleted, re-created with another id, deployed without
  its `BufferData` node) are not sent after a restart; every flush logs a warning naming them. One `BufferData` node
  per pipeline is supported (two nodes in one pipeline share that pipeline's buffer).

### Changed

- AB#11755: the SDK no longer brings MassTransit along. `MessageEndpointMonitor`, `MessageEndpointHealthCheck`,
  `PipelineDebuggerException` and `DebugPipelineLogger` use the package `Meshmakers.Octo.Common.DistributionEventHub`, which
  now runs on Wolverine (events) and RabbitMQ.Client (commands); the wire format and the queue names are unchanged, so adapters
  on the old and on the new package exchange commands and routed events on one broker. The adapter's endpoint monitor reads
  the hub's health check `masstransit-bus` (name kept) and still reports a failed start, also after the adapter has stopped the hub; a start that waits for an
  unreachable broker is judged after the hub's start retries (about 100 s), not after the earlier 30 s grace. A consumer that
  relied on the transitive MassTransit packages has to reference them itself.

### Added

- Runs of a pipeline, or of a named group of pipelines of a tenant, can be kept from overlapping (AB#11359): the optional
  setting `concurrency` on triggers with `group`, `whenBusy` (`Reject`, `Wait`, `Coalesce`) and `maxWait`. Without it
  every trigger behaves as before. `FromPipelineDataEvent@1` and `FromExecutePipelineCommand@1` answer or report a refused
  start with a code (`PIPELINE_RUN_ACTIVE`, `PIPELINE_RUN_WAIT_TIMEOUT`, `PIPELINE_RUN_NESTED`,
  `PIPELINE_RUN_WAIT_CANCELLED`); an event that waits during a new deployment goes back to its queue. `FromHttpRequest@2`
  answers a refused start with 409 (`errorMessage`, `errorCode`, `activeExecutionId`); a waiting request keeps its place
  during a new deployment and gets `PIPELINE_RUN_TRIGGER_GONE` when its route is no longer there. An adapter with its
  own `ITriggerContext` starts its runs through `IPipelineRunStarter`. A trigger marked with
  `[NodeConcurrencyNotSupported]` refuses the setting at deployment (`PIPELINE_CONCURRENCY_NOT_SUPPORTED`).
  No run under the setting starts while an update changes its pipeline; it starts after the update with the new definition.
  `IPipelineRegistryService` has the new members `IsUpdating`, `BeginUpdate` and `TryGetRegistrationForStart`. Details:
  `docs/run-concurrency.md`.

- A frozen non-web adapter is restarted (AB#11759): `AdapterLivenessHeartbeatService` rewrites the heartbeat file
  `/tmp/adapter-alive` every 10 s from a thread-pool timer, independent of the communication controller (offline start
  keeps working), and deletes it on stop; it is the first hosted service of `AdapterBuilder`. Options
  `Adapter:LivenessHeartbeatEnabled` (default true), `Adapter:LivenessHeartbeatFilePath`,
  `Adapter:LivenessHeartbeatInterval`. Charts probe the file's age (exec `livenessProbe`). Details:
  `docs/adapter-liveness.md`.

- An adapter that does not receive messages from the broker no longer looks healthy (AB#11052): the new health check
  `AdapterMessageEndpoints` (tag `ready`) reports Degraded with the endpoints that are down, and the log has one Error
  `Adapter does not receive messages: ...` per outage and one Info when it is over. `/healthz/ready` still answers 200
  and nothing restarts the adapter. Details: `docs/adapter-hub-registration.md`.

- Durable entries for edge adapters (AB#11572): new nodes `PutDurableEntry@1`, `GetDurableEntry@1`,
  `ReadDurableEntries@1` and `ConfirmDurableEntry@1` write, read (oldest first, without removing) and confirm JSON
  values by key in named areas of a local store that survives a restart of the adapter (`IDurableEntryStore`, one
  LiteDB file per adapter, `DurableEntryStore:FilePath`). Every write is one transaction, also over several areas,
  followed by a forced checkpoint; a failed write (a full disk included) fails the node; nothing is deleted before it
  is confirmed. The store is not separated by tenant, so the nodes refuse to run on a pool member. LiteDB 5 does not guarantee that a commit is flushed to disk. One LiteDB version for every package
  (`OctoLiteDbVersion`, build error `OCTO0002` on another). Details: `docs/nodes.md`.

- Offline start of a dedicated adapter (AB#11572): `Adapter:OfflineStartEnabled` (default off) with
  `Adapter:OfflineConfigurationFilePath` and `Adapter:OfflineConfigurationKeyFilePath` (a mounted 32-byte key) stores
  the last applied configuration encrypted with AES-256-GCM (owner-only file) and starts the pipelines from it while
  the communication controller, identity or name service cannot be reached. With the switch on,
  `HubReadinessProbeEnabled` and `HubRegistrationRecoveryEnabled` default to false (an explicit value wins) and the
  health check `AdapterOfflineReadiness` (tag `ready`) reports pipelines registered and durable store writable. The
  first registration afterwards updates the running pipelines instead of restarting them, a reconnect applies the
  returned configuration, the first token is taken in the background, the name check reads only the broker host,
  tries once and only warns, execution reports are sent from a background queue, and `AdapterEventHubStarter`
  (an adapter service calls it instead of `IEventHubControl`) starts the message bus in the background, so an
  unreachable broker does not hold the start. With the switch off nothing changes. Details: `docs/adapter-hub-registration.md`, `docs/adapter-hub-authentication.md`.

- HTTP trigger for every ASP.NET Core adapter host (AB#11573): `FromHttpRequest@2` (same name, version and
  properties as in the mesh adapter) with its route table, route middleware and response guard now lives in
  `Meshmakers.Octo.Sdk.Common.Web` (`AddHttpRequestTrigger()`, `UseHttpRequestTriggers()`); its configuration and
  `HttpMethod` in `Meshmakers.Octo.Sdk.Pipeline`. Caller check, audit, error mapping and dry run are seams
  (`IHttpRouteCallerCheck`, `IHttpRouteAudit`, `IHttpRouteErrorMapper`, `IHttpTriggerDryRunEndpoints`) a host
  replaces. Defaults for an adapter without the identity service: the site token (`Adapter:HttpTrigger:SiteToken`,
  header `X-Octo-Site-Token`, constant-time compare; no token configured refuses every route with 403, a missing or
  wrong token 401; a route with `requiredRoles` does not start; the header never reaches the pipeline data), a
  log-only audit (route, method, status, duration) and no dry run. Browser pages of the origins in
  `Adapter:HttpTrigger:AllowedOrigins` may call the routes (CORS); none configured means none allowed. The route table
  is thread-safe, and a replaced pipeline cannot remove the route of its successor. Details: `docs/nodes.md`.

- New transformation node `Count@1` (AB#9944, Feature AB#5953): writes the number of items of the array at `path`
  to `targetPath` as an integer. An empty array, a missing path and a null value give 0; an object or primitive
  fails the node naming its path. The schema requires a `targetPath` that is not blank and rejects unknown
  properties; an omitted `targetPath` fails the node at runtime instead of replacing the document with the count,
  and `Append`/`Prepend` onto a target that is not an array fail the node naming its path; onto no value or `null`
  they write a new one-item array. `targetValueWriteMode: Merge` fails the node before anything is written, with a
  `PipelineConfigurationException` naming the node path and `targetPath` (AB#10744), also for `targetPath: $`.
  Details: `docs/nodes.md`.

- New transformation nodes `Gzip@1` and `Gunzip@1` (Feature AB#9505): compress a value from `valuePath` or `value`
  with gzip (RFC 1952) and restore it byte-exact. Bytes are base64 strings in the data context (the `Hash@1`
  convention); text is encoded strictly with `encoding` (`Utf8` default); `compressionLevel` `Optimal` (default),
  `Fastest` or `SmallestSize`; `Gunzip@1` writes text or bytes (`outputType: String|Bytes`) and fails above
  `maxOutputBytes` (default 64 MiB). Invalid, truncated or corrupt gzip data, a missing value and an invalid
  configuration (also a `targetPath` of `$`) fail the node with node path and a `COMPRESSION_*` code. The strict
  schema rejects invalid configurations at deploy time when the controller's `EnablePipelineSchemaValidation` is on;
  unknown properties are always rejected. Details: `docs/nodes.md`.

- **AB#10592** — `VerifiedPrincipal.ClientId` (init-only, `string?`): the `client_id` of a verified bearer caller, set by
  the trigger that verified the token, so the mesh adapter names the caller in the engine's write-guard log lines by
  its client, never by the subject. Not a constructor parameter: the record's constructor stays binary compatible.

- `Math@1` gains the optional `roundingMode` for `operation: Round` (AB#10644, Feature AB#5953): `ToEven` (default)
  keeps today's banker's rounding on double bit for bit; `HalfUp` rounds commercially on decimal, a midpoint away from
  zero (0.005 -> 0.01, 1.005 -> 1.01, 2.665 -> 2.67, -1.005 -> -1.01, where `ToEven` gives 0.00, 1.00, 2.66, -1.00).
  Under `HalfUp` a `decimalPlaces` outside 0..28 fails the node naming `decimalPlaces`, and a value outside the decimal
  range (NaN, Infinity, |x| > 7.9e28) is skipped with a warning naming `itemPath` and `path`. Other operations ignore
  the option. Details: the Math@1 page of the documentation.

- New transformation node `Take@1` (AB#9943, Feature AB#5953): keeps `count` items of the array at `path` after
  skipping `skip` items, in input order, and writes them to `targetPath`. `countPath` and `skipPath` read the numbers
  from the data context and take precedence; their value must be a non-negative integer, else the node fails naming
  node and path. `count` 0 or less gives an empty array, a count beyond the list the whole remaining list. Missing,
  null and non-array input as `Sort@1`. The schema requires `count` or `countPath` and rejects unknown properties.
  Details: `docs/nodes.md`.

- New transformation node `Sort@1` (AB#9942, Feature AB#5953): orders the array at `path` by one or more `keys`
  (`keyPath` relative to the item, `$` for arrays of simple values; `direction` `Ascending` (default) or
  `Descending`) and writes it to `targetPath`. Stable; numbers numeric, strings ordinal, ISO 8601 date-time and date
  strings chronological; mixed types grouped as numbers, strings, objects, arrays, booleans, date-times (reversed for
  a descending key); null and missing keys last in both directions. An empty array gives an empty array, a missing
  or null array leaves the target unchanged, any other value fails the node naming its path. The schema rejects a
  definition without keys, with an empty `keyPath` or an unknown `direction`. Details: `docs/nodes.md`.

- The generated pipeline schema refers the nodes of Switch@1 `cases[].transformations` and `default` (every
  property of a transformation node typed `NodeConfiguration`) to `$defs/TransformationNode` (AB#9943, Feature
  AB#5953), as it does for `transformations`, so the deploy-time schema validation checks those nodes against
  their own type; before, they were checked only against the empty base record and any node passed there.
  Details: `docs/pipeline-and-adapter-framework.md`.

- New control node `Fail@1` (AB#9941): ends the whole pipeline execution as failed on purpose. Exactly one of
  `message` and `messagePath` (a string is used as it is, any other value as JSON; a missing value gives
  `No message found at path '<path>'`), optional `code` and `conditionPath`. The execution's error message is
  `<code>: <message>` with a code and `<message>` without; the failure kind stays `Failed` and OutputData set before
  by `SetPipelineExecutionResult@1` is still reported. With `conditionPath` it fails only when the value is boolean
  `true`; `false`, null or a missing value continue to the next node, any other value is an ordinary error naming
  node path and condition path. Inside `ForEach@1` it ends the whole run, also with `continueOnError: true` (never
  collected into `errorsPath`). Values registered as secret are masked in message and code, also inside an object or
  array read from `messagePath`. It throws the new
  `PipelineFailedOnPurposeException` (public type, internal constructor: only the SDK creates it, always with a
  redacted message); the orchestrator redacts it again like every pipeline exception (the copy keeps the type and the
  node path) and logs it as one warning line with node path and message (no stack trace, no error). The new public
  `PipelineRunFailureLogging` (`ILogger.LogPipelineRunFailure`, `INodeContext.PipelineRunFailure`, `IsFailedOnPurpose`)
  is the one rule for hosts and triggers: an error with the exception for any failed run, nothing for a Fail@1;
  `FromPipelineDataEvent@1`, `FromExecutePipelineCommand@1` and `FromPolling@1` use it.
  The schema rejects a `Fail@1` with neither or both of `message`/`messagePath`, with a null or blank message source
  and with an unknown property, through the new configuration attribute `[NodeRequiresExactlyOneOf]` (a `oneOf` of
  `required`, plus `type: string`, `minLength: 1` and `pattern: \S`) and `[NodeSchemaStrict]`
  (`additionalProperties: false`, as for `Sort@1` and `Take@1`); nodes without it stay lenient. The schema rejects a deployment only where the
  controller validates pipelines (`EnablePipelineSchemaValidation`, default off); at run time the node rejects both or
  neither message source (a blank value counts as not set), and an unknown property fails when the pipeline
  definition is loaded. Inside `BufferData@1` a `Fail@1` ends the buffer's scheduled run like a completed one: it
  runs again after the buffer time, not every second, and is logged once as a warning, not as an error; the chunk being
  sent stays unsent and goes out with the next run, the later chunks are still sent in the same run, so a `Fail@1`
  that repeats on one chunk never stalls the buffer. A secret used as a property name in the `messagePath` value is
  masked as well, unless the secret contains a quote, a backslash or a control character (JSON still escapes those).
- `AdapterOptions.AssetRepositoryServicesUri` (AB#9563, env `OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI`): optional base
  URI of the asset repository, no default. The mesh adapter's `DeployPipeline@1` deploys through the CK method
  `Pipeline.Deploy-1` when it is set and keeps the REST call while it is empty. Unset stays a supported state.

- New package `Meshmakers.Octo.Sdk.PostgreSqlNodes` with the load node `PostgreSqlWrite@1` (AB#10172, Feature
  AB#8674): upserts or deletes rows of an external PostgreSQL table by key columns. The rows of one execution are one
  transaction; on an error it is rolled back and the execution fails. Values are bound parameters, table and column
  names are validated and quoted. Connection data comes from a `System.Communication/PostgreSqlConfiguration` named by
  `serverConfiguration`; the password is masked in every diagnostic output, and errors and logs are built without row
  values (limits for constraint names chosen by a trigger: `docs/postgresql-write.md`). Honours dry run. An adapter adds
  the node with `AddPostgreSqlNodes()`. Details: `docs/postgresql-write.md`.

- The pipeline runtime names the caller of runtime-entity reads (AB#9824): `EtlDataOrchestrator` opens a
  `RuntimeReadScope` execution scope (tenant, pipeline rtId, data flow rtId, execution id) per execution, and the
  orchestrator and `ChildNodeBase` (ForEach, For, If, Switch, Group, ...) open a node scope (node type, node path)
  around every node. The engine uses it to report an unbounded read once per execution and node; no read, result
  or error changes. Needs the `Meshmakers.Octo.Runtime.Contracts` package with `RuntimeReadScope`.

- `Logger@1` logs values from the data context (AB#9335, Feature AB#9249). New optional properties:
  `messagePath` (JSONPath to the message; exactly one of `message` and `messagePath` is required),
  `level` (`Debug`, `Information`, `Warning`, `Error`; default `Information`), `attributes` (list of
  `name` plus `value` or `valuePath`, at most 20, emitted as structured log properties) and
  `missingValue` (text for a missing or null value, default `<missing>`). Missing data never fails
  the node; objects and arrays are logged as compact JSON; the message is limited to 2048 and every
  attribute value to 256 characters, ending in `...[truncated]` when cut; values registered as secret
  are masked. Every Logger@1 line also carries the attribute `NodePath`, and `TenantId` and
  `PipelineRtId` when the execution's `IEtlContext` can be resolved (always in the mesh adapter and
  the SDK's adapter host). The attributes reach the log output through the SDK's pipeline loggers; a
  custom `IPipelineLogger` that does not override `Log` drops them. An invalid configuration fails
  the execution with a `PipelineConfigurationException`, which the orchestrator reports wrapped in a
  `DataPipelineException`. The node schema publishes the new properties.
- `IPipelineLogger.Log(LogLevel, nodeId, nodePath, message, attributes)` and
  `INodeContext.Log(LogLevel, message, attributes)`: log a message as a value with structured
  attributes. Both are default interface members, so existing implementations keep compiling.

### Changed

- `Logger@1`: `message` is no longer required (see `messagePath`). Existing definitions keep the body
  format `<nodePath>: <message>` and level Information. The new limits apply to them too: a static
  message longer than 2048 characters is now cut, and values registered as secret are masked. The
  message is now passed as a value instead of a format template; braces such as `{0}` were already
  kept verbatim by NLog when no arguments were given, and now no longer depend on that.

### Fixed

- The chart `octo-plug-simulation` never starts the adapter with a trust store that lacks the private root CA
  (AB#11762): the
  `update-ca-certs` init container runs with `set -eu`, needs no network (no `apk add`; alpine's stock bundle plus
  `secrets.rootCa`, image pulled `IfNotPresent`) and fails unless the merged bundle holds exactly stock + mounted
  certificates. Before, an edge box that booted without DNS started the adapter with the stock bundle (TLS
  PartialChain) until the pod was deleted; now a failure keeps the adapter container from starting and Kubernetes
  retries the init container with back-off. Same pattern as the octo-mesh-adapter chart. Test:
  `bash tests/chart/test-ca-init.sh` (helm; docker and openssl for the `--network none` run).

- CI now runs every test project under `tests/` instead of only `Sdk.Common.Tests` (AB#11606), so the parity,
  integration and any later test project can no longer be skipped silently.
- An adapter registers again within seconds after a controller restart or a tenant update (AB#11572): a
  registration on a dead hub connection is handed back to the reconnect loop at once instead of waiting up to 30 s per
  attempt (70 to 100 s in total before); the in-place back-off is 1 s per attempt. Details:
  `docs/adapter-hub-registration.md`.

- **AB#10705** — Pipeline schema generation no longer hangs or loses descriptions when two schema registries generate
  at the same time (parallel tests, several adapters in one process). NJsonSchema's XML docs reading
  (Namotion.Reflection 3.5.0) edits a static cache in place without a lock; every `JsonSchema.FromType` of the SDK now
  runs under one process-wide lock (`NJsonSchemaGenerationGate`). Consumers get the fix with the next package: the
  mesh adapter (and the adapters built on its SDK), the SAP, Loxone and Modbus adapters, and every other adapter built
  on `Sdk.Pipeline` or `Sdk.Adapters`. The test projects log the name of a test that runs longer than 30 s
  (`xunit.runner.json`, `longRunningTestSeconds`).

- An adapter that is stopped before its hub connection is up no longer logs
  `Error during initialization of adapter execution service` or reports a failed deployment
  (AB#10402): `AdapterExecutionService.StartAsync` treats the cancellation of a requested stop as a
  normal shutdown and logs it at Info. The flaky `AdapterBuilderExitCodeTests` healthy-stop test now
  configures a real dedicated adapter (it lacked `AdapterRtId`, so the legitimate configuration error
  appeared whenever the execution service ran before the stop), and a new test stops the adapter
  deterministically while it connects. Details: `docs/adapter-hub-registration.md`.

- An adapter whose host fails to build or start now ends its process with exit code 1 instead of 0
  (AB#9682), so Kubernetes shows a crash instead of a clean exit. `AdapterBuilder.Run` and
  `WebAdapterBuilder.RunAsync` log one ERROR line naming the exception type and message
  (`Adapter stopped because of an exception: <type>: <message>`), flush NLog and end the process
  with `Environment.Exit(1)`; signatures are unchanged. `Environment.Exit` is needed because a host
  that fails in `StartAsync` leaves foreground threads behind: before, such a process logged the
  refusal and then hung instead of exiting. A normal stop (SIGTERM, drain exit, `StopApplication`)
  and a cancellation after a shutdown request while starting still return normally and end with 0.
  The deliberate startup refusals (a datastore host that does not resolve, an `AdapterPool` section
  that does not bind) are such failures.
- An adapter whose `BackgroundService` faults, or cancels itself before a shutdown was requested (an
  `HttpClient` timeout in `ExecuteAsync`), now ends its process with exit code 1 instead of 0
  (AB#9744), also when it happens while a stop request cancels the start. The guard's one ERROR line
  names the service type and the original exception type and message. A normal stop still ends with 0.
  Once the host has started, the builders switch `HostOptions.BackgroundServiceExceptionBehavior` from
  `StopHost` (the default) to `Ignore` and stop the host themselves; while it starts, `StopHost` stays in
  force. They do not take over when a hosted service is registered as transient. An adapter that
  configured `Ignore` keeps running after a fault and ends with 1 when it is stopped.
