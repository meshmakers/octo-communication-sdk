---
description: The concurrency setting of a trigger - run guard, waiting starts, what a refused start becomes, and what happens on a new deployment.
applies_to: src/Sdk.Pipeline/Services/*PipelineRun*.cs, src/Sdk.Pipeline/EtlDataPipeline/Configuration/{TriggerConcurrencyConfiguration,NodeRunStartKindAttribute,TriggerNodeConfiguration}.cs, src/Sdk.Pipeline/EtlDataPipeline/AdapterTriggerContext.cs, src/Sdk.Pipeline/EtlDataPipeline/Nodes/Triggers/**
---

# Keeping runs apart

`concurrency` on a trigger (`TriggerNodeConfiguration`) keeps the runs of a pipeline, or of a named group of pipelines of
one tenant, from overlapping. It is **opt-in**: without it a trigger starts its runs independently of the active ones.

```yaml
triggers:
  - type: FromPipelineDataEvent@1
    concurrency:
      group: billing     # optional; without it the setting covers the pipeline itself
      whenBusy: Wait     # required: Reject, Wait or Coalesce
      maxWait: 00:05:00  # optional, only with Wait
```

Use it for a pipeline that reads the state, checks it and then writes. It does not replace reading the state: the run that
waited has to read what the run before it wrote, so read after the start, not from the input.

## The setting

`PipelineRunPolicyResolver` turns the settings of a trigger into one `PipelineRunPolicy`; the guard knows only that.
`PipelineRegistryService` resolves every trigger when a pipeline is registered, so a setting that makes no sense is a
deployment error:

- `whenBusy` is missing (the error names the three values), or `group` is an empty text. Leave `group` out to cover the
  pipeline itself; YAML reads a `group:` without a value as left out. The same holds for `concurrency:` with nothing below
  it: the trigger then has no setting, the deployment succeeds without a warning, and runs overlap.
- `maxWait` without `Wait`, zero, negative or above the upper bound. Default and upper bound: HTTP request 30 s and 30 s,
  manual run 20 s and 20 s, every other trigger 10 min and 20 min.
- `Coalesce` on a trigger that is not scheduled: the input of a start would be lost.
- `concurrency` together with `allowConcurrentExecution: true` (`IAllowConcurrentExecutionConfiguration`).
- `concurrency` on a trigger that cannot deal with a refused start yet (`[NodeConcurrencyNotSupported("reason")]` on its
  configuration record). The error starts with `PIPELINE_CONCURRENCY_NOT_SUPPORTED` and names the trigger. The table below
  lists these triggers.

A trigger declares with `[NodeRunStartKind(...)]` on its configuration record how its runs come about; without the
attribute it is `Event`. The rule of a trigger without the setting comes from `IPipelineRunDefaultPolicy`, the one place to
change when a kind of trigger is to be protected without it.

## Which triggers support it

| Trigger | `concurrency` | A start that is refused or ended |
|---|---|---|
| `FromHttpRequest@1`, `FromHttpRequest@2` | yes | 409 to the caller |
| `FromExecutePipelineCommand@1` | yes | error to the caller |
| `FromPipelineDataEvent@1` | yes | failed execution; an event that waits during a new deployment goes back to its queue |
| `FromPipelineTriggerEvent@1` | yes, also `Coalesce` | failed execution; the next tick comes anyway |
| `FromPolling@1` | yes | failed execution; the next interval comes anyway |
| `FromNotificationSchedule@1` | yes | failed execution; the preference is served again with its next tick |
| `FromWatchRtEntity@1` | yes | failed execution; the change is not offered again, so read the state instead of relying on every change |
| `FromEmail@1` | refused | the mails would not be offered again, or be imported twice |
| `FromMicrosoftGraphEmail@1` | refused | the mail would count as a failed import, or be imported twice |
| `FromMicrosoftGraph@1`, `FromSignal@1` | refused | the messages count as read before the run starts and would be lost |
| `FromTeamsBot@1` | refused | the message would be acknowledged without a run, and a long wait makes the Bot Framework send it again |
| `FromSendNotification@1` | refused | the refused run would start later after all |

A new trigger has to be decided: either its starts can be refused without a hidden loss, a late start or a second run, or it
carries `[NodeConcurrencyNotSupported]`. `TriggerConcurrencySupportTests` (here and in octo-mesh-adapter) fails for a trigger
that is in neither group. Triggers of other adapters accept the setting as long as they do not carry the attribute.

## The guard

`IPipelineRunGuard`, one per process. A run occupies its **pipeline and its group**, both taken in one step, so a run of a
group also keeps other guarded runs of its own pipeline from starting, and two starts with crossing keys cannot deadlock.
Group names are trimmed and compared without regard to case. Tenants never affect each other.

- **Every run is registered**, also one without the setting. It never waits, but a guarded start sees it. A pipeline with
  several triggers should carry the setting on all of them: a start without it overlaps.
- **Waiting starts go in the order of their arrival.** A new start never overtakes a waiting one it shares a key with, and
  `Reject` also refuses while others wait.
- **A slot is released by the end of the run and by nothing else.** There is no expiry, because an expired slot would allow
  the overlap. A run that hangs holds its slot until the adapter restarts; the guard logs a warning every 15 minutes.
- **`Coalesce`**: all starts during an active run become one run after it. A restart of the adapter loses the noted run
  until the next tick; a new deployment does not. When its turn comes, the noted run follows the new definition like a
  waiting start (below); it is reported as a failed execution when its trigger is gone.
- **Nested runs**: a start whose caller waits for the result (`ToPipelineDataEvent@1` with `awaitResult`) and which would
  have to wait for that caller is refused at once. A cycle over several pipelines or over HTTP is not recognised: when A
  (group g) awaits B (no setting) and B awaits C (group g), C waits for A and A for C, and the group is blocked until the
  longest wait of C is over.
- Dry runs neither wait nor keep others waiting.

Limits: the guard lives in the adapter process. Several replicas of one adapter and different adapters do not share it, a
restart releases it, and a run on an adapter pool does not pass it.

## Starting a run

Every `ITriggerContext` implementation starts its runs through `IPipelineRunStarter.StartAsync`. The task of the run disposes
the slot as its last step. The run uses the `PipelineRegistration` it is handed and keeps it until its end
(`TriggerContext.KeepRegistrationOfRun`), also without the setting: a deployment or removal takes the registration out of the
registry while the run works, and `EndExecutePipelineAsync` still has to find the run (AB#11885). `PipelineRunContractTests`
holds what an implementation has to keep; a repository with a trigger context of its own runs a copy of it.

A start that does not become a run throws `PipelineRunRefusedException`. Its message starts with the code:

| Code | Meaning |
|---|---|
| `PIPELINE_RUN_ACTIVE` | `Reject`, and a run is active or waiting; names the active run and since when |
| `PIPELINE_RUN_WAIT_TIMEOUT` | `maxWait` is over, or the update of the pipeline takes too long (below) |
| `PIPELINE_RUN_NESTED` | it would wait for a run that waits for it |
| `PIPELINE_RUN_WAIT_CANCELLED` | the wait was ended by a new deployment, the stop of the adapter or a caller who has gone; nothing ran, start again |
| `PIPELINE_RUN_TRIGGER_GONE` | while the start waited, the pipeline was deployed again without its trigger, or removed; nothing ran |

A trigger that answers its caller sets `ExecutePipelineOptions.RefusalIsAnswered`. Otherwise the refused start is reported
as a failed execution, so that it is visible. A bus trigger answers a refusal and **returns**: the event hub retries every
exception after 1, 5 and 15 seconds, and the refused run would start after all.

**HTTP triggers** answer every refusal with 409 and the fields `errorMessage`, `errorCode` and `activeExecutionId` (null
when no active run is in the way). Any other failure stays a 500. A caller who disconnects leaves the line
(`TriggerCallerContext.RequestAborted`); a run that has begun goes on.

## The order of a deployment

`PipelineRegistryService` stops the triggers of a changed or removed pipeline **first** and takes it out of the registry
**afterwards**; the new one is registered **before** its triggers start (AB#11890). A trigger can accept a start until its
stop has ended, for example an event the broker had delivered already. Without the setting such a start runs with the old
definition; the other way round it met no pipeline and was lost. For every trigger this means:

- **Pipeline data event**: the stop of the endpoint waits for the accepted events, at most 30 seconds. Events that are still
  in the queue wait there for the next deployment, also when the pipeline was removed for good.
- **HTTP request**: the route is gone as soon as its trigger stops, so a request gets a 404 until the new route is there. A
  request that was let in before runs. Only one that reaches its start after the pipeline has left the registry gets a 500.
- **Manual run and awaited command**: what the endpoint has accepted runs, and its caller normally gets the real answer.
  Under redeploys without a pause a caller can run into its own timeout (30 seconds) all the same, also when the pipeline
  ran.
- **Cron tick**: an accepted tick runs, one at a time as always.
- **A trigger that fails to stop or needs longer than 30 seconds**: the pipeline leaves the registry all the same and the
  deployment goes on. A run that has begun goes on with its old definition. An event that such an endpoint takes later runs
  with the new definition; if none is registered, it goes back to its queue after a short pause.

`PipelineRunStarter` signals a start that met no registration with `PipelineNotRegisteredException`: nothing ran, so the
trigger may repeat it. `FromPipelineDataEvent@1` sends the event back to its queue, as it does with a waiting event (below).
When the broker does not confirm that, a failed execution is reported and the event ends in the error queue.

## Waiting starts and a new deployment

**No guarded run starts while an update changes its pipeline.** The registry decides under one lock
(`IPipelineRegistryService.TryGetRegistrationForStart`) that no running update changes or removes the pipeline, and hands
out the registration. So a start whose turn comes in the moment of the update, or that arrives during it, begins after the
whole update has ended and with the new definition, and an update that begins afterwards finds a run that has started. An
update that leaves the pipeline as it is does not hold its starts back. Limits: `maxWait` with `Wait`, 10 seconds with
`Reject`, 20 minutes for a noted `Coalesce` run; after that the start is refused with `PIPELINE_RUN_WAIT_TIMEOUT`.

Exception: a start whose caller waits for its result (`CallingPipeline`) takes the registration that is there. It belongs to a
run that works already, and the update may wait for the end of that run. It still waits when its group is busy: if the outer
run has no setting and an HTTP start of the same group arrives during the update before the awaited one, the three wait for
each other until the stop of the triggers gives up after 30 seconds; the outer run then fails with
`PIPELINE_RUN_WAIT_CANCELLED`.

**HTTP requests and ticks of the cron trigger keep their place.** The trigger sets `ExecutePipelineOptions.IsSameTrigger`; the starter then follows the
pipeline across deployments, compares the new definition when its update has ended and again before the run starts:

- The trigger is there with the same settings: the start keeps its place and runs with the new definition.
- Its `concurrency` changed: the start waits again under the new settings, behind the starts that wait there already.
- The trigger is gone, or the pipeline is not registered 10 seconds after the update of the registry has ended:
  `PIPELINE_RUN_TRIGGER_GONE`. The update itself does not count, however long it takes to stop the old triggers of all
  changed pipelines (`IPipelineRegistryService.IsUpdating`). A restart of the adapter inside its process (tenant update)
  counts as one update until the pipelines are registered again (`BeginUpdate`).
- For `FromHttpRequest@2` other access rules (`allowAnonymous`, `requiredRoles`) count as another trigger, because the
  waiting caller was let in by the old ones.

`maxWait` counts from the first wait; a deployment does not start it again.

**Cron trigger without the setting**: the stop of its endpoint waits up to 30 seconds for the active run. A run that takes
longer goes on, and the next tick starts a run of the new deployment beside it. Give long scheduled runs the setting.

**Cron trigger** (`FromPipelineTriggerEvent@1`, octo-mesh-adapter): when the pipeline is deployed again, the handler of a
waiting tick returns, so the endpoint can stop, and the start goes on waiting in the process. The tick is acknowledged by
then: if the process ends hard before its run, it is lost until the next one. When the adapter stops in order, the waiting
tick goes back to its queue; after the restart it waits anew. The adapter does not know whether the schedule is still
enabled: a tick that fired before its trigger was disabled runs, as one that is still in the queue does.

The other triggers end their waiting starts. A trigger that sets neither `IsSameTrigger` nor `StartCancellation`, for
example `FromPolling@1`, needs nothing for that: the starter ends the wait when the triggers of its own deployment stop, and
reports a failed execution with `PIPELINE_RUN_WAIT_CANCELLED`. A start that such a trigger begins while it is being stopped
ends the same way, at once. Only a trigger context that does not derive from `TriggerContext` cannot tell its own deployment
from the next one.

A bus trigger passes a token in `ExecutePipelineOptions.StartCancellation` and cancels it in `StopAsync`, after it has begun
to stop its endpoints. Otherwise the stop would wait up to 30 seconds for the waiting start. A run that has begun is not
affected.

- **Manual run and awaited command**: the caller gets `PIPELINE_RUN_WAIT_CANCELLED` at once. If the process ends hard, no
  answer can come and the timeout of the caller applies.
- **Pipeline data event**: the trigger sends the event back to its own queue and acknowledges it after the broker has
  confirmed the new message. The new deployment runs it. Delivery is **at least once**, and the order among waiting events
  can change. If the broker does not confirm the event within 5 seconds, a failed execution is reported and the event ends
  in the error queue; it can still run when the broker got it and only the confirm was late. If the process ends hard, the broker delivers waiting and running events again.

Throwing the cancellation out of the handler would not bring the event back: the event hub retries it in the same process
and then moves it to the error queue.

With `Wait`, `FromPipelineDataEvent@1` takes one event at a time; the others stay in the durable queue. An event is
acknowledged after its run, and the broker takes an unacknowledged one back after 30 minutes, so wait and run together have
to stay below that. A pipeline that runs longer than about 10 minutes must not rely on the full 20 minutes of `maxWait`. For
an awaited command choose `maxWait` below the timeout of the caller: a caller that has given up does not end the wait.
