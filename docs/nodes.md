---
description: Built-in node inventory and the behaviour of DateTime, ExecuteCSharp, Logger, Fail and the durable entry nodes, and the HTTP trigger.
applies_to: src/Sdk.Pipeline/EtlDataPipeline/Nodes/**, src/Sdk.Pipeline/EtlDataPipeline/DefaultPipelineLogger.cs, src/Sdk.Common.Web/HttpTriggers/**
---

# Node inventory (`src/Sdk.Pipeline/EtlDataPipeline/Nodes/`)

- **Triggers**: `FromPipelineDataEvent@1`, `FromExecutePipelineCommand@1`, `FromPolling@1`
- **Control**: `ForEach`, `For`, `Group`, `If`, `Switch`, `ObjectIterator`, `SelectByPath`, `Fail`
- **Extracts**: `SetJson`, `SetPrimitiveValue`, `SetArrayOfPrimitiveValues`,
  `GetPipelineConfigByWellKnownName`
- **Transforms**: `Concat`, `FormatString`, `Map`, `Project`, `Flatten`, `Join`, `Distinct`, `GroupBy` (not the editor container `Group`), `Sort`, `Take`, `Count`, `Math`,
  `LinearScaler`, `Hash`, `Base64Encode`/`Decode`, `Gzip`/`Gunzip`, `ConvertDataType`, `DateTime`, `TransformString`,
  `ExecuteCSharp`, `Logger`, `PrintDebug`, `SumAggregation`
- **Loads**: `ToPipelineDataEvent@1`, `ToWebhook@1`, `SetPipelineExecutionResult@1`
- **Buffering**: `Buffer`, `BufferRetrieval`
- **Durable entries**: `PutDurableEntry@1`, `GetDurableEntry@1`, `ReadDurableEntries@1`, `ConfirmDurableEntry@1`

Domain nodes (entity CRUD, stream data, HTTP, files, PDF, mail, …) live in `octo-mesh-adapter`, not
here.

`PostgreSqlWrite@1` is in the package `Meshmakers.Octo.Sdk.PostgreSqlNodes`, which an adapter adds with
`AddPostgreSqlNodes()`: see `postgresql-write.md`.

The HTTP trigger `FromHttpRequest@2` has its configuration here (`Nodes/Triggers/FromHttpRequestNodeConfiguration2.cs`)
and its node in `Meshmakers.Octo.Sdk.Common.Web`, which an ASP.NET Core adapter host adds with
`AddHttpRequestTrigger()`: see the section at the end.

## `Sort@1` orders an array by keys

`keys` is a list of `keyPath` (JSONPath relative to the item, `$` = the item itself for arrays of simple
values) and `direction` (`Ascending`, the default, or `Descending`); a later key orders the items whose
earlier keys are equal. The sort is stable: items with equal keys keep their input order. The result is
written to `targetPath` (`targetPath` = `path` sorts in place).

- **Types**: numbers compare numerically, strings ordinal (culture-independent, `"B"` before `"a"`),
  strings that are ISO 8601 date-times or dates (`2024-01-01T10:00:00+02:00`, `2024-01-01`; the
  System.Text.Json profile) chronologically as instants (a value without offset is read as UTC),
  `false` before `true`. Objects and arrays are not compared by content.
- **Mixed types** are grouped in the type order of MongoDB's sort: numbers, strings, objects, arrays,
  booleans, date-times; a descending key reverses that order too.
- **Null and missing** keys come last in both directions (as Elasticsearch's default `missing: _last`);
  a missing key never fails the node.
- **Input**: an empty array gives an empty array at `targetPath`; a missing or null value at `path`
  leaves `targetPath` unchanged (like `Distinct@1` and `GroupBy@1`); any other non-array value fails the
  node with `PipelineExecutionException.PathMustBeArray`, which names the node path.
- **Deployment**: the schema requires `keys` with at least one entry, a non-empty `keyPath` per key and
  a known `direction`, and rejects unknown properties on the node (`[NodeSchemaStrict]`, see
  `pipeline-and-adapter-framework.md`), so the controller's schema validation rejects such a definition with the node's
  location (`/transformations/n`; the controller validates only with `EnablePipelineSchemaValidation` on). At runtime the same mistakes fail the node with a
  `PipelineConfigurationException` naming the node path.

Tests: `SortNodeTests` (node behaviour), `SortNodeConfigurationTests` (YAML, pipeline schema).

## `Take@1` keeps the first items of an array

Keeps `count` items after skipping `skip` items, in input order, and writes them to `targetPath` ("top N"
after `Sort@1`, or paging). `countPath` and `skipPath` read the numbers from the data context and take
precedence over `count` and `skip` (as `For@1`'s `countPath`).

- **Bounds**: `count` 0 or less gives an empty array, a `count` beyond the list gives the whole
  (remaining) list; `skip` 0 or less skips nothing, a `skip` beyond the length gives an empty array.
- **From data**: the value at `countPath`/`skipPath` must be a non-negative integer (`2.0` counts as 2);
  a missing, null, negative, fractional or non-number value fails the node with a
  `PipelineExecutionException` naming the node path and the path (as `For@1` fails for a null or
  negative `countPath`).
- **Input**: the same rule as `Sort@1` — an empty array gives an empty array, a missing or null value at
  `path` leaves `targetPath` unchanged, any other non-array value fails the node with `PathMustBeArray`.
- **Deployment**: the schema requires `count` (integer) or `countPath` (non-empty) and rejects unknown
  properties (`[NodeSchemaStrict]`); the rule across the two properties is an NJsonSchema
  `[JsonSchemaProcessor]` (`TakeNodeSchemaProcessor`, an `anyOf`). At runtime a configuration without
  both fails the node with a `PipelineConfigurationException` naming the node path.

Tests: `TakeNodeTests` (node behaviour), `TakeNodeConfigurationTests` (YAML, pipeline schema).

## `Count@1` counts the items of an array

Writes the number of items of the array at `path` to `targetPath` as an integer (a JSON number without
fraction, `7`, not `7.0`). There is no filter: count a filtered list by filtering it first.

- **Write settings**: the count is written with the node's write settings, whose defaults
  (`targetValueWriteMode: Overwrite`, `targetValueKind: Simple`, `documentMode: Extend`) give the plain number.
  Other settings change the result: `targetValueKind: Array` writes `[7]`, and `Append` or `Prepend` add the count
  to the array at `targetPath`: a new one-item array where there is no value or `null`; any other value there
  fails the node before anything is written, with `PipelineExecutionException.PathMustBeArray` naming the node
  path and `targetPath`. With `documentMode: Replace` the document is cleared first, so the count lands in a new
  one-item array. An explicit `targetPath: $` replaces the whole document with the number, whatever the other write
  settings.
- **`targetValueWriteMode: Merge`** merges an object into an object, and a count is never an object, so `Merge`
  fails the node before anything is read or written, with a `PipelineConfigurationException` naming the node path,
  `targetPath` and `Merge`. This holds for every `targetPath`, `$` included, and for `documentMode: Replace` (the
  document is not cleared).
- **Empty, missing, null**: when the array at the configured `path` is empty, or `path` points to no value or to
  `null`, the node writes `0`. Unlike `Sort@1` and `Take@1`, the target is written in every case, so a later node
  can rely on it. An omitted `path` is not a missing value: it defaults to `$`, the whole document, so an object
  there fails the node (next point) and an array there is counted.
- **Not an array**: an object or a primitive at `path` fails the node with
  `PipelineExecutionException.PathMustBeArray`, which names the node path; it is never counted as 1.
- **Deployment**: the schema requires a `targetPath` with at least one non-whitespace character
  (`CountNodeSchemaProcessor`, an NJsonSchema `[JsonSchemaProcessor]`) and rejects unknown properties
  (`[NodeSchemaStrict]`). The Communication Controller checks the schema only when its option
  `EnablePipelineSchemaValidation` is on (default off). The runtime check does not depend on it:
  `CountNodeConfiguration` leaves `targetPath` unset instead of inheriting `$`, so an omitted, empty or blank
  `targetPath` fails the node with a `PipelineConfigurationException` naming the node path, and never replaces the
  document with the count.

Tests: `CountNodeTests` (node behaviour), `CountNodeConfigurationTests` (YAML, pipeline schema),
`TopNWithCountPipelineTests` (`Sort@1`, `Take@1` and `Count@1` in one pipeline).

## `Math@1` rounding mode

`operation: Round` rounds the number at `itemPath` to `decimalPlaces`; `roundingMode` decides the midpoint rule
(AB#10644). Every other operation ignores `roundingMode` (and `decimalPlaces`).

- **`ToEven`** (default, the behaviour before the option existed): `Math.Round(double, decimalPlaces)`. It scales by
  10^decimalPlaces in binary first, so the result follows the binary value: 0.005 -> 0.00, 0.125 -> 0.12,
  1.005 -> 1.00, 2.665 -> 2.66, but 2.675 -> 2.68 (2.675 x 100 is exactly 267.5 as a double). Regression tests pin
  these values; do not change this path.
- **`HalfUp`**: the double is converted to `decimal` (15 significant digits, so 1.005 becomes 1.005m) and rounded with
  `MidpointRounding.AwayFromZero`: 0.005 -> 0.01, 1.005 -> 1.01, -1.005 -> -1.01. The result is written back as a
  double JSON number, like every other operation.
- **Limits under `HalfUp`**: `decimalPlaces` outside 0..28 fails the node before any item with
  `PipelineExecutionException.ConfigurationPropertyOutOfRange` naming the node path and `decimalPlaces`; a value
  outside the decimal range (NaN, Infinity, |x| > 7.9e28) is skipped with a warning naming `itemPath` and `path`.
  The conversion keeps 15 significant digits: a value with more digits (from about 1e15, e.g. 1234567890123456)
  silently loses its last digits under `HalfUp`, where `ToEven` keeps them. Money amounts stay far below that.

Tests: `MathNodeTests` (section `roundingMode`), `MathNodeConfigurationTests` (YAML, schema).

## `DateTime@1` time zone operations

Operation ordinals are persisted in deployed pipelines and the generated schema maps names onto them,
so new operations are **only appended** (`DateTimeOperationDto`; `DateTimeOperationDto_AppendsNewOperations…`
pins every ordinal). Still `DateTime@1`: no node version, no CK change.

- `ConvertToTimeZone` (11): UTC instant → **wall clock** of an IANA zone, result Kind `Unspecified`
  (serializes without `Z`). A source without Kind is read as UTC.
- `ConvertFromTimeZone` (13): wall clock → **UTC instant**, result Kind `Utc`. The zone comes from
  `valuePath` or `value`; unknown/empty zone fails the node.
- `StartOfMonth` (14): first of the month, 00:00, **keeps the Kind** of the source, no zone conversion.

🔴 `ConvertFromTimeZone` takes the **clock fields as written in the value** as local time: `Z`, a UTC
offset (`+05:00`) and no marker at all are all ignored, so the result never depends on the machine's
zone. `GetSourceWallClock` starts with the same strict typed `Get<DateTime?>` as the other operations
(only ISO 8601 date-times are valid; `"12:00:00"` or `"07/15/2026"` fail instead of being completed with
today's date). Only a value that comes back as Kind `Local` — STJ converts a value with an offset to the
**host's** local time, which would shift the clock fields by a host-dependent amount — is parsed again
from its text (`DateTimeOffset.TryParse`, invariant, `AssumeUniversal`). The error message formats the
value with the invariant culture and keeps fractional seconds. Daylight saving time is fixed by contract: a non-existing local time (spring gap) **fails the
node** (`PipelineExecutionException.LocalTimeDoesNotExist`, names value and zone); an ambiguous local
time (autumn repeat) maps to the **earlier** instant (daylight saving offset = the larger one of
`GetAmbiguousTimeOffsets`). `TimeZoneInfo.ConvertTimeToUtc` is deliberately not used: for an ambiguous
time it picks the standard-time offset, i.e. the later instant. The only round trip that cannot hold is
the second pass of the repeated hour (its wall clock equals the first pass). A lenient mode for the gap
(shift forward) would be a separate story, not an option.

## ExecuteCSharp argument typing

`ExecuteCSharp@1` arguments are declared in the generated script with the real C# type for their
`DataType`: the scalars map to `string`/`int`/`long`/`bool`/`double`/`DateTime`, and the **array**
kinds map to typed CLR arrays — `StringArray → string[]`, `IntArray`/`IntegerArray` → `int[]`,
`RecordArray → object[]` (elements stay `JsonElement` for complex records). Those three are ALL the
array kinds `AttributeValueTypesDto` defines; everything else falls back to `object`. Incoming values
are materialized into those arrays regardless of shape (typed array, `JsonElement`/`JsonNode` array,
or a native list from a fixed configuration `Value`), and array `ReturnType`s materialize `T[]`,
`List<T>` and lazy LINQ enumerables alike. Previously array arguments were declared `object` and
arrived as a boxed `JsonElement`, so `foreach` over them failed to compile — pipeline scripts written
against that era cast the argument via `((JsonElement)arg).EnumerateArray()`; such scripts must be
made version-tolerant while pre-fix adapter images are still deployed: assign the argument to an
`object` first (`object value = arg;`), then test `value is JsonElement` and fall back to the typed array.
On a new image `arg` has a static array type, so neither a direct `(JsonElement)arg` cast nor an
`arg is JsonElement` pattern compiles; going through `object` compiles on both image generations. Null/absent arguments still coalesce to the type's default
(`null` for arrays).

### A JSON type that does not match the declared `dataType`

Argument resolution runs **before** the script, so a deserializer throw there is invisible to any
`try`/`catch` inside the script and — with no `continueOnError` on `ExecuteCSharp@1` or the
per-item `ForEach@1` — kills the whole iteration. The production case was an LLM emitting
`documentNumber` as an unquoted JSON number for an argument declared `String`: STJ has no
number→string coercion, so `Get<string>` threw.

`ResolveTypedFromPath` therefore tries the strict typed read first (fast path unchanged) and only
on `JsonException`/`FormatException` falls back to `ResolveLeniently`: number→`String` becomes the
raw token text, `"true"`→`Boolean` parses, numeric strings parse **invariant**, and the array kinds
convert element-wise. Every fallback conversion logs a **warning** naming the argument and both
types. A value that genuinely cannot be converted (an object where a `Double` is declared) still
throws, now as a `PipelineExecutionException` that names argument, path, declared type and found
kind — a silent null would be worse than the throw.

🔴 Two things are deliberate. The coercion sits in the **node**, not in `SystemTextJsonOptions.
Default` — that bundle is shared by the whole engine and every adapter, and a string converter
there would change behaviour far outside this node. And **`DateTime` stays strict**: STJ reads only
its ISO 8601-1:2019 *extended* profile (e.g. `2026-07-15T12:00:00Z`; the basic form `20260715T120000Z` is
rejected, so pipeline authors must not rely on it), and whatever it rejects (`"01.02.2026"`, a bare Unix number) is
ambiguous; `DateTime.Parse` under the invariant culture would guess a month/day order rather than
fail. Note that numeric strings into `Double`/`Int` already parsed before that fallback —
`SystemTextJsonOptions.Default` inherits `NumberHandling.AllowReadingFromString` from the CK
engine's `RtSystemTextJsonSerializer.CreateDefault()`, and the parity converters honour it.

### Missing argument paths: `optional`, `defaultValue` and one warning per execution

A missing `valuePath` used to log one WARNING **per record**; inside a `ForEach@1` over optional
fields that was ~808k warnings a day in production.
`ScriptArgument` now has two additive fields, and existing YAML runs unchanged:

| Field | Effect |
|---|---|
| `optional: true` | A missing path is silent (per-record line at Debug only). |
| `defaultValue` | Passed when the path is missing **or** holds null (instead of null, which the script sees as its declared type's default: null, 0, false, `DateTime.MinValue`). Converted to `dataType` on **every** execution, also when the path resolves, so an inconvertible default fails the first run with a message naming argument, type and value — not the first record that misses it. YAML hands a scalar default over as a string, the JSON pipeline serializer as a boxed `JsonElement`; scalars are unwrapped before the conversion (`JsonElement` is not `IConvertible`). |

A missing path of a **non-optional** argument is counted in the execution's
`PipelineLogAggregator` (`INodeContext.LogAggregator`, one instance per execution, inherited by child
node contexts like `SecretRegistry`) and reported **once per execution and argument** as a warning
with the count (`… was not found in {MissingCount} record(s) of this execution …`).
`EtlDataOrchestrator` flushes it in its `finally` block — on success and failure, before the debugger
ends — so the line also reaches the Studio debug panel. Entries are keyed by the node **configuration
object** (same instance for every iteration; the node path carries the iteration index) plus the
argument name. A path that exists with value null stays silent, as before.

`optional` is `bool?` on purpose (YamlDotNet writes null for `optional:` without a value, and a
non-nullable value type would also be marked required in the generated schema). The JSON schema
types `defaultValue` as any value; the type check against `dataType` is the runtime check above.
A node context without an aggregator (test doubles, custom `INodeContext`) warns per record as before.
Tests: `ExecuteCSharpNodeTests` (`*OptionalArgument*`, `*NonOptional*`, `*Default*`, `*NullValuedPath*`,
`*WithoutAggregator*`) and `ExecuteCSharpOptionalArgumentPipelineTests` (orchestrator, YAML, schema).

## `Logger@1` logs DataContext values with level and attributes

Still `Logger@1`, no node version: `message` (static) or `messagePath` (exactly one, else
`PipelineConfigurationException`, which `EtlDataOrchestrator` wraps in `DataPipelineException.NodeExecutionFailed`
like every node exception that is not already a `DataPipelineException`), `level` (`[DefaultValue(Information)]`, so YAML's `OmitDefaults` keeps `Debug`) (`Debug|Information|Warning|Error`, default Information),
`attributes` (`name` + `value`/`valuePath`, `valuePath` wins as in `SetPrimitiveValue@1`, at most 20,
unique names, reserved: `TenantId`, `PipelineRtId`, `NodePath` and the JSON log fields), `missingValue`
(default `<missing>`). Missing data never fails the node; non-strings render as compact JSON; message
≤ 2048, attribute values ≤ 256 characters including the `...[truncated]` marker; values go through
`SecretRegistry.Redact` before they are cut.

- **Body format unchanged by decision:** `<nodePath>: <message>` like every pipeline
  log line, so existing Logger@1 lines and Dash0 *contains* filters keep working. The node path is also
  an attribute. The limits and the secret masking apply to existing definitions too (a static message
  over 2048 characters is cut).
- **The message is a value, never a template.** `IPipelineLogger.Log(level, nodeId, nodePath, message,
  attributes)` and `INodeContext.Log(level, message, attributes)` are **default interface members**
  (implementers such as octo-mesh-adapter's test fakes keep compiling; the defaults forward the
  message without arguments and drop the attributes). `DefaultPipelineLogger.Log` logs a
  `PipelineLogRecordState` — a key/value list **without** `{OriginalFormat}` — with a formatter that
  returns the body, so NLog takes the body as it is and writes the attributes as event properties,
  i.e. top-level fields of the adapters' JSON log line that Dash0 promotes to attributes.
- `TenantId` and `PipelineRtId` come from `IEtlContext`, resolved lazily from the node context's
  service provider; when the pipeline runs with a context type for which the host did not call
  `RegisterEtlContext`, the line is written without them rather than failing the node.
- Values are redacted **before** they are cut, and objects/arrays as a tree before they are
  serialized, property names included (JSON escaping would hide a secret with a quote or backslash
  from text redaction); `NodeContext.Log` masks attribute names as well as values.
- The Studio debug log (`DebugPipelineLogger`) shows the message only, not the attributes.

Tests: `LoggerNodeTests` (node behaviour, limits, redaction, braces, invalid configuration),
`LoggerNodeNLogOutputTests` (JSON log line through NLog, pre-change baseline), and
`LoggerNodeConfigurationTests` (YAML/JSON, schema, FormatString@1 → Logger@1 pipeline run, default
interface members, Studio debug log).

## `SetPipelineExecutionResult@1` stores the result of the run

`SetPipelineExecutionResultNode` writes the value at `path` as JSON text to `IEtlContext.PipelineExecutionResult`. The
trigger context reports it as `OutputData` at the end of the run, whatever its end status.

- **A run only reports a result that it wrote itself.** Without the node, or when `path` holds nothing, the run
  reports none. The controller builds the answer of a CK method call from the same value.
- **Limitation:** `SetPipelineExecutionResult@1` is not supported inside `BufferData@1`.
- **Never put a value of one run into `IEtlContext.Properties`:** all runs of a pipeline registration share that dictionary.
  It is for what has to outlive a run, such as limits and statistics.
- `PipelineExecutionResult` has no default implementation, so a context that implements `IEtlContext` itself has to hold it.

Tests: `PipelineExecutionResultPerRunTests` (with the real context creator).

## `Fail@1` ends a run as failed on purpose

`FailNode` (`Nodes/Control/FailNode.cs`) throws `PipelineFailedOnPurposeException`, a
`DataPipelineException`, so the existing Failed path of `AdapterTriggerContext.EndExecutePipelineAsync`
reports it: status `Failed`, failure kind `Failed`, the exception message as error message, and the
OutputData a `SetPipelineExecutionResult@1` stored before (read in the `finally` block).

- **Configuration:** exactly one of `message` and `messagePath` (blank counts as not set), optional `code`
  and `conditionPath`. Both or neither are rejected twice: by the schema at deploy time
  (`[NodeRequiresExactlyOneOf]` injects a `oneOf` of `required` alternatives and `type: string`, `minLength: 1`
  and `pattern: \S` on both properties, so a null or blank value is rejected too) and by the node at run time
  (`PipelineExecutionException.ConfigurationPropertiesExactlyOneRequired`). `[NodeSchemaStrict]`
  keeps `additionalProperties: false` for this node, as for `Sort@1` and `Take@1`; nodes without it stay lenient
  (`RemoveAdditionalPropertiesConstraint`). The controller applies the schema only with
  `EnablePipelineSchemaValidation` (default off). The node itself does not check for unknown properties: at run
  time an unknown property fails when the adapter loads the pipeline definition, before any node runs.
  `FailNodeSchemaTests` validates a definition against the schema of the node it names.
- **Error message format, fixed:** `<code>: <message>` with a code, `<message>` without. `messagePath`
  uses a string as it is and any other value as compact JSON; a missing or null value gives
  `No message found at path '<messagePath>'` and still fails the run. A value from `messagePath` is
  redacted as a tree before it is serialized (JSON escaping would hide a secret from text redaction);
  message and code go through `SecretRegistry.Redact` before the exception is built. The exception's
  constructor is internal, so only the SDK creates it. The orchestrator still passes it through
  `RedactException` in its per-node catch and again before the warning line, as every other
  `DataPipelineException`: `PipelineSecretRegistry` copies it as a `PipelineFailedOnPurposeException`
  (node path kept, message and code masked), so its type survives redaction.
- **Condition:** with `conditionPath` only boolean `true` fails; `false`, null and a missing value call
  the next node with the data unchanged; any other value is an ordinary `PipelineExecutionException`
  naming node path and condition path.
- **Loops:** the exception passes every control node unchanged and ends the whole run. `ForEach@1`
  with `continueOnError: true` does not collect it into the iteration errors or `errorsPath`.
- **Logging:** `EtlDataOrchestrator` logs one warning `Pipeline ended as failed by node <path>: <message>`
  and no error; the per-node catch logs nothing for it. Hosts and triggers log a failed run through
  `PipelineRunFailureLogging` (`ILogger.LogPipelineRunFailure`, `INodeContext.PipelineRunFailure`): an
  error with the exception for any failure, nothing for a Fail@1, whose warning the orchestrator wrote.
  `FromPipelineDataEvent@1`, `FromExecutePipelineCommand@1` (detached completion) and `PollingService`
  (`FromPolling@1`) use it here, the mesh adapter's trigger context and triggers there.
- **Buffer:** the transformations of `BufferData@1` run as a scheduled run of `BufferScheduler` with no
  execution record, behind the internal `BufferRetrievalNode`. That node passes a `Fail@1` on instead of
  logging it as a chunk error: the chunk being sent stays unsent and is sent again by the next run, the
  later chunks are still sent in the same run, and the first failure is passed on after the last chunk. A
  `Fail@1` that repeats on the same chunk therefore holds back only that chunk, never the buffer. The
  scheduler ends the run like a completed one: it runs again after the buffer time instead of on the next
  one-second tick, and logs no error for it.
- **Field names in buffered data:** the edge buffer gives the name `_type`, which LiteDB reads itself, no meaning
  (AB#11916); `EdgeBufferMapper` therefore converts the data. Exception: a data point with a field `_Id`, `_ID` or `_iD`
  at its top level is still not stored; `_id` is. Two names that differ only in upper and lower case become one field,
  because LiteDB compares field names without regard to case. Test: `BufferFieldNameTests`.

Tests: `FailNodeTests` (node behaviour), `FailNodePipelineTests` (orchestrator, ForEach, log levels,
execution record through `AdapterTriggerContext`), `FailNodeSchemaTests` (deploy-time validation as the
controller does it), and the trigger tests `FromPipelineDataEventNodeTests`,
`FromExecutePipelineCommandNodeTests`, `PollingServiceTests`, `BufferSchedulerTests` and `BufferRetrievalNodeTests`.

## `Gzip@1` and `Gunzip@1` compress and restore a value losslessly

`Gzip@1` compresses a value with gzip (RFC 1952) and writes the compressed bytes to `targetPath`; `Gunzip@1` restores
it byte-exact. Both read the input from exactly one of `valuePath` (data context) and `value` (static string) and write
with the usual target options. Files: `Nodes/Transforms/GzipNode.cs`, `GunzipNode.cs`, `GzipCodec.cs`.

- **Byte representation**: bytes in the data context are a **base64 string** (standard alphabet, padded), the
  convention of `Hash@1` (`inputFormat: Base64`) and `Base64Decode@1`; the data context has no binary type. The output
  of `Gzip@1` is always such a string; `Gunzip@1` reads one.
- **Text**: `Gzip@1` with `inputType: String` (default) encodes a string with `encoding` (`Utf8` default, `Utf16`,
  `Utf16BigEndian`, `Utf32`, `Ascii`, `Latin1`; no byte order mark); any other JSON value (number, boolean, object,
  array) is compressed as its compact JSON text. `inputType: Bytes` reads a base64 string and compresses its bytes.
  `Gunzip@1` writes the text decoded with `encoding` (`outputType: String`, default) or the bytes as base64
  (`outputType: Bytes`). Encoders and decoders are strict: a character the encoding cannot represent, or bytes that
  are not valid in it, fail the node (`COMPRESSION_INVALID_TEXT`) instead of being replaced by `?` or U+FFFD, so a
  round trip is either exact or an error.
- **Compression**: `compressionLevel` `Optimal` (default), `Fastest`, `SmallestSize` (`System.IO.Compression`
  levels). An empty input is written as a valid empty gzip member: `GZipStream` writes nothing at all when nothing was
  written to it, which no gzip tool accepts.
- **Decompression**: several concatenated gzip members are read as one stream (as `gzip -d` does). The input must
  start with the gzip magic bytes; `GZipStream` returns the data read so far without an error when the input ends
  inside a member, so the node compares the trailer of the last member (CRC32 and size, RFC 1952) with the end of
  the output and fails on a mismatch; a last member with size 0 must end with an empty final deflate block, so a
  cut through zero bytes is not taken for an empty member. A corrupt stream or a wrong checksum fails the same way
  (`COMPRESSION_INVALID_GZIP_DATA`).
- **Limit**: `maxOutputBytes` (default 67108864 = 64 MiB, 1 to 536870912 = 512 MiB, so that the output fits into one .NET string as text or base64) caps the decompressed size; the node reads in
  chunks and fails as soon as the output would exceed it (`COMPRESSION_OUTPUT_TOO_LARGE`), so a decompression bomb
  never materialises more than the limit.
- **Errors**: every failure is `[<node path>]: <code>: <node> <message>`, with the codes in `GzipErrorCodes`
  (`COMPRESSION_INVALID_CONFIGURATION`, `COMPRESSION_VALUE_NOT_SET`, `COMPRESSION_INVALID_INPUT`,
  `COMPRESSION_INVALID_GZIP_DATA`, `COMPRESSION_OUTPUT_TOO_LARGE`, `COMPRESSION_INVALID_TEXT`). Configuration errors
  are `PipelineConfigurationException`, the others `PipelineExecutionException`. A missing or null `valuePath` value
  fails the node; there is no silent null. Messages never contain the payload.
- **Target**: `targetPath` must name a path below the root. It defaults to `$` in `TargetPathNodeConfiguration`, so
  a missing `targetPath` would replace the whole data context with a string; both nodes reject `$` (and a blank
  path) with `COMPRESSION_INVALID_CONFIGURATION`.
- **Deployment**: both configurations are `[NodeSchemaStrict]`; `GzipNodeSchemaProcessor` requires exactly one of
  `value` (a string) and `valuePath` (a non-blank string) and a `targetPath` other than `$`. Enums and the
  `maxOutputBytes` range (`[Range]`) come from the configuration type. The controller applies the schema only with
  `EnablePipelineSchemaValidation` (default off); an unknown property is rejected at deployment either way, by the
  adapter's deserializer. At run time both-or-neither of `value`/`valuePath`, the target path, an unknown enum value
  and the `maxOutputBytes` range fail the node with `COMPRESSION_INVALID_CONFIGURATION`. Option properties are
  nullable (YamlDotNet rule above), the defaults are resolved in the node.
- **Secrets**: like `Base64Encode@1`, the output is a reversible encoding that the by-value redaction of
  registered secrets does not recognise. Do not compress a value that holds a revealed secret: debug snapshots and
  `SetPipelineExecutionResult@1` would show it, and anyone can decompress it.
- **Verify before store** needs no extra node: `Gzip@1` to `$.xmlGz`, `Gunzip@1` from there to `$.xmlCheck`, `If@1`
  (`path: $.xmlCheck`, `operator: NotEquals`, `valuePath: $.xml`) with a `Fail@1` inside, then the store step.

Tests: `GzipNodeTests` (round trips incl. a 5 MB XML and binary data, interop with the `gzip -9 -n` fixture
`TestData/Gzip/sample.xml.gz` and `GZipStream`, errors, decompression bomb), `GzipNodeConfigurationTests` (YAML,
pipeline schema, the verify-before-store pipeline through the orchestrator).

## Durable entry nodes keep entries across restarts

`PutDurableEntry@1`, `GetDurableEntry@1`, `ReadDurableEntries@1` and `ConfirmDurableEntry@1` write, read and confirm
entries of the adapter's local durable store (`IDurableEntryStore`, `Nodes/DurableEntries/`). An entry is a JSON
value under a key in a named area; it survives a restart of the adapter process (a container restart only on a
persistent volume, see Store). The store belongs to the process, not
to a tenant, so it serves only a dedicated (edge) adapter: on a pool member (`IAdapterTenantScope.IsPoolMember`),
which runs pipelines of several tenants, the four nodes refuse to run with a configuration error. The storage engine sits behind the interface: nodes and
hosts see only `IDurableEntryStore` (`Put`, `PutMany`, `TryGet`, `Read`, `Confirm`, `CheckWritable`).

- **Store**: `LiteDbDurableEntryStore`, one LiteDB 5 file per adapter, one shared `LiteDatabase` opened on first use
  with `Connection=direct` and no password; an area is a collection, an entry the document
  `{ _id: key, seq: ..., value: ... }`. All areas are collections of the same file, so one transaction covers several
  areas (`PutMany`). The file path comes from the configuration section `DurableEntryStore:FilePath`
  (`DurableEntryStoreOptions`, bound by `AdapterBuilder` and `WebAdapterBuilder`); the default is
  `<LocalApplicationData>/.<entry assembly>/durable-entries.db`. In a container that default lies in the writable
  layer and survives only a restart of the process, not of the container: an entry survives a container restart only
  when `DurableEntryStore:FilePath` names a file on a persistent volume. `AddDataPipeline()` registers the store as a
  singleton (`TryAdd`, so a host can replace it). The database is kept only once it opened: a failed open is thrown
  to the caller and tried again on the next call.
- **Writes**: every write (`Put`, `PutMany`, `Confirm`) runs under one lock of the store in one explicit LiteDB
  transaction, **followed by a forced checkpoint** that copies the committed pages from the LiteDB log into the data
  file before the write returns. A failed write (file not openable, a full disk, a document above the LiteDB size
  limit, a disposed store) rolls the transaction back and throws to the node, which fails the run; it is never logged
  and swallowed as `LiteDatabaseExtensions.WithTransaction` of the edge buffer does. When the checkpoint fails after
  the commit the caller gets the exception too; writing again is safe (upsert).
- **Full disk**: after an I/O error LiteDB 5 cannot use the open database any more: the failed transaction blocks
  later writers, and its finalizer ends the process. `ReopeningLiteDatabase` therefore gives the database up and opens
  the file again on the next call, for the durable store and for both databases of the edge buffer (chunk and
  metadata). A write works again as soon as the disk has space, without a restart; what was committed before is kept.
  Each time a database is given up, a warning in the log says so. Calls run under one lock per database, so none works
  with a database that another one gives up. Only the data points of a closed chunk are read outside that lock, while
  the caller enumerates them: a closed chunk takes no more writes and has one reader. `LiteDbOpenTransactions` reads
  three private LiteDB fields for this (LiteDB issue #2828); when they are missing, the database stays referenced and
  the file is opened again at most once per minute. Both classes can go with LiteDB 6. The edge buffer still drops a
  data point it could not write, with an error in the log.
- **File still in use after a full disk**: LiteDB 5 can leave a file handle open after a failed write or a failed open,
  and then cannot open the file again when the full disk has cut off its last page. `LeftFileHandles` then forces one
  garbage collection, which closes the handle, and the file is opened again at once. That stops the process for a
  moment, so it happens only for a file that failed before, at most once per 10 seconds for all local databases of the
  process, with a warning in the log. A write therefore usually works at the latest about 10 seconds after the disk has
  space again. When several databases failed, one can have to wait for a second round, about 20 seconds. Calls in
  between fail at once. When the file stays in use after 6 such attempts, another process holds it: it is still tried
  every 10 seconds, without a garbage collection. LiteDB can also open a file at first although a handle is left, and
  need it for itself only later, for example after a flush that closed the chunk on a full disk. A file that failed is
  therefore remembered until one garbage collection has run for it or until it is deleted. So when another process holds
  such a file later, that can cost one garbage collection that would not be needed. A file that is in use without an
  earlier failure is not affected: the call fails, no garbage collection is forced, and the next call tries again at
  once.
- **Nothing is deleted before it is confirmed**: reading (`GetDurableEntry@1`, `ReadDurableEntries@1`) never removes
  an entry; only `ConfirmDurableEntry@1` deletes one.
- **One LiteDB version**: every package of this repository that uses LiteDB references `$(OctoLiteDbVersion)` from
  `Directory.Build.props`; a `PackageReference` to another LiteDB version fails restore and build with `OCTO0002`.
- **Limit**: in LiteDB 5 a commit is not guaranteed to be flushed to disk (`LiteDB/Engine/Disk/DiskService.cs` at tag
  `v5.0.21`, LiteDB issue #2818; fixed only in the 6.0 prereleases). The forced checkpoint narrows the window in which
  a committed entry lives only in the log; it does not make the write an fsync. An entry written shortly before a power
  loss or a crash of the machine may be lost. This is read from the LiteDB source and issue, not measured; the XML
  documentation of `LiteDbDurableEntryStore` states the same.
- **`area`**: a letter or underscore, then letters, digits or underscores, at most 60 characters; compared without
  regard to case. Any other name fails the node with a `PipelineConfigurationException` naming the node path.
- **`keyPath`**: the key is the string at `keyPath`, or a number there in its JSON text (`42`). A missing value,
  `null`, an empty or blank string, an object or an array fails the node with a `PipelineExecutionException`
  naming the node path and `keyPath`.
- **`PutDurableEntry@1`** stores the value at `path` (default `$`, any JSON value; `null` is stored as an entry
  holding null) and replaces an entry with the same key. No value at `path` fails the node. The data context is
  passed on unchanged.
- **`GetDurableEntry@1`** writes the stored value to `targetPath` with the node's write settings. **A missing entry
  writes JSON `null`** to `targetPath`, the same as an entry stored as null, so a following `If@1` can branch on it.
- **`ReadDurableEntries@1`** (strict schema) writes up to `maxCount` entries of `area` (default 100, at least 1) to
  `targetPath` as an array of `{ "key": ..., "value": ... }`, oldest first (the order in which a key was first
  written; replacing an entry keeps its place). An empty area writes an empty array. Entries a run read but did not
  confirm are read again by the next run.
- **`ConfirmDurableEntry@1`** (strict schema) deletes the entry under the key at `keyPath` in `area`. An entry that is
  already gone is not an error, so a confirmation can be repeated. A pipeline confirms an entry only after its own
  work with it succeeded (for example, the upload of an outbox entry).

Tests: `LiteDbDurableEntryStoreTests` (round trip, a new store instance on the same file reads the entry, upsert,
missing key, null, areas, failed writes throw, one transaction over several areas rolled back as a whole, a full disk
through a failing stream, readers and writers while the database is reopened, read order and limit, confirm, writable
check, area and key rules, registration), `ReopeningLiteDatabaseTests` (LiteDB fields, reopening once per minute),
`LiteDbFullDiskTests` (full disk and space again for the edge buffer and the store, in the process
`tests/LiteDbFullDiskProbe`; on Linux with user namespaces also on a real full volume),
`DurableEntryNodeTests` (all four nodes, missing key, number key, key and value errors, failed write fails the node,
node registration), `FailNodeSchemaTests` (the two new nodes are strict). There are no crash or power-loss tests of
LiteDB; its flush behaviour is documented above from its source.

## `FromHttpRequest@2` publishes an HTTP route (`Sdk.Common.Web/HttpTriggers/`)

The trigger publishes `method` + `path` under the adapter's tenant prefix (`/{tenant}{path}`, compared without regard to
case) and runs the pipeline for every request on it. Properties: `method` (`Get`, `Post`, `Put`, `Delete`), `path`,
`allowAnonymous`, `requiredRoles`. The data root of a run is the request: `path`, `method`, `principal` (only when the
caller check verified an identity), `headers` (without `Authorization`, `Proxy-Authorization`, `Cookie` and the
credential header of the caller check), `body` (parsed JSON for `application/json` and the JSON media types, text for
`text/plain`, base64 with `bodyEncoding` for binary data), `files`/`formData` for multipart forms and `query`. The answer
is the final data root without the request envelope (`HttpResponseGuard`); a failed run answers 500 with
`{"errorMessage": "<the node's message>"}`. A known path with another method keeps the empty 200 of the released
node version. The route table is a concurrent dictionary: routes are published and removed while requests are read.
A route handle removes only the route it published: when a configuration update replaces a pipeline, a late or
repeated stop of the old node cannot remove the route the new node published on the same method and path.

A host adds it with `AddHttpRequestTrigger()` on its `IDataPipelineBuilder` and `UseHttpRequestTriggers()` on its
application (after its authentication middleware when its caller check reads the user). The settings come from the
section `Adapter:HttpTrigger` (`HttpTriggerOptions`; environment variables `OCTO_ADAPTER__HTTPTRIGGER__SITETOKEN`,
`OCTO_ADAPTER__HTTPTRIGGER__ALLOWEDORIGINS__0`, ...). Four seams, each registered with `TryAdd`, so a host that
registers its own before the call keeps it:

| Seam | Default | What it decides |
|---|---|---|
| `IHttpRouteCallerCheck` | `SiteTokenCallerCheck` | Who may call a route; which header never reaches the data; which routes are refused when published |
| `IHttpRouteAudit` | `LogOnlyHttpRouteAudit` | What is recorded per published route and per answered request |
| `IHttpRouteErrorMapper` | `NoHttpRouteErrorMapper` | Which exceptions of the host's services become an answer instead of the generic error body |
| `IHttpTriggerDryRunEndpoints` | `NoHttpTriggerDryRunEndpoints` | Whether a route is dry-runnable |

**Site token (default caller check).** Every route needs `Adapter:HttpTrigger:SiteToken` in the header
`X-Octo-Site-Token`, also a route with `allowAnonymous`. Without a configured token every call is answered 403 (fail
closed); a missing, wrong or repeated header 401. The values are compared in constant time (SHA-256 of both,
fixed-time comparison). The header never reaches the pipeline data, not even on a route that receives the credential
headers, and no principal or token is passed on. A route with `requiredRoles` fails to publish (`HttpRouteException`),
so its pipeline does not start: the site token names no caller. Keep the token in a secret.

**Browser callers (CORS).** `Adapter:HttpTrigger:AllowedOrigins` lists the origins (`scheme://host[:port]`) whose
pages may call the routes, for example a kiosk page served from another local port. A preflight (`OPTIONS` with
`Access-Control-Request-Method`) of a listed origin for a published method and path is answered 204 with
`Access-Control-Allow-Origin` (the origin), `Access-Control-Allow-Methods` (the requested method),
`Access-Control-Allow-Headers` (`Content-Type, Authorization, X-Octo-Site-Token`), `Access-Control-Max-Age` (600) and
`Vary: Origin`; it runs no caller check and no pipeline. A request of a listed origin gets
`Access-Control-Allow-Origin` and `Vary: Origin` and is checked as any other. Origins are compared exactly, without
regard to case and a trailing slash; a wildcard, the opaque origin `null` and a repeated `Origin` header match
nothing. Empty (the default): no CORS header is ever written, so a page of another origin cannot call a route; this
is the behaviour of a host that configures nothing, also of the central mesh adapter.

**Log-only audit (default).** One information line per published route (method, route) and per answered request
(method, route, status, duration), also for a refused call. `HttpRouteAuditEntry` carries nothing else, so no request
body, header, token or query value can reach an audit.

Tests (project `Sdk.Common.Web.Tests`): `HttpRouteServiceTests` (route matching, wrong method, body parsing,
credential headers, principal, response guard, error body, audit per request, route table under concurrent change,
stale handle, configuration updates while requests are answered), `SiteTokenCallerCheckTests` (fail closed, 401
cases, withheld header, no principal, refused roles, wrong method), `HttpRouteCorsTests` (preflight and request of a
listed origin, none configured, other origins, wildcard, unknown method or path, repeated header),
`LogOnlyHttpRouteAuditTests` (no request value in an audit line), `FromHttpRequestNode2Tests` (route, error mapper,
dry run, stop, registration defaults, settings from `Adapter:HttpTrigger`, a route with required roles does not start),
`EdgeHostWithoutCentreTests` (the real `WebAdapterBuilder` host in-process, the communication controller and the
identity service on a port nothing listens on: the pipeline starts from the stored configuration of the offline start
and answers a caller with the site token within a time bound; a caller without it gets 401).
