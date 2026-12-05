# Per-item behaviours: actor, queue or event log

Date: 2026-12-02. Issue: #14. Scope: options note only. No code or contract change. The owner decides; this note picks no option.
Labels: **[assumption]** = not checked against code or a primary source. File references are to this repo at `b7428db`.
Related: [processing-model-architecture.md](processing-model-architecture.md) covers the wider "item with hooks" idea (blackboard, event sourcing, Karakeep). This note covers only how a behaviour attaches to the flow of one item.

## 1. What a behaviour is

The ticket names three kinds: webhooks, notifications and extra steps. They differ:

| Kind | Changes the item? | Must it finish before the item is "done"? | Failure effect |
|---|---|---|---|
| Extra step (for example OCR, tag suggestion) | Yes: it writes artifacts or fields | Yes, when later steps need its output | Decides the item status |
| Notification (for example "item summarised") | No | No | Should not change the item status **[assumption: owner intent, not stated in the ticket]** |
| Webhook | No (it calls out) | No | Same as notification. Needs retry and a target URL |

Only extra steps fit the plan today. The other two are side effects of an event. Options 1 to 3 differ most in how they treat the side-effect kinds.

## 2. Facts about the current code

- Events exist only as status changes and step records. The runner sets `processing` first (`PipelineRunner.cs:36`), writes one `CaptureStep` per done step (`PipelineRunner.cs:89`, `SaveAsync` at `:160`), then sets `summarised` or `processed` (`PipelineRunner.cs:97-106`). There is no event type, no event table and no publisher.
- The plan is one handler per step, in a fixed order, picked by `CanHandle` (`IHandler.cs:32`, `HandlerRegistry` at `IHandler.cs:120`). `PipelineSteps.InOrder` is `fetch, extract, summarise` (`Contract.cs:201-208`). A handler that is not one of those steps cannot run: the plan is built only from `InOrder`. D51 says "no DAG".
- A handler declares `Inputs` and `Outputs` (`IHandler.cs:26-29`). The runner stores outputs in the content store after a step is done (`PipelineRunner.cs:81-87`).
- A queue message is `ItemId`, `Reason`, optional `FromStep`, `Kind`, `Lane` (`Contract.cs:144-149`). `Kind` null means a pipeline run. The worker poisons a job with any other kind (`JobProcessor.cs:76-82`). So `kind` is reserved but has no second consumer yet.
- The worker claims from lanes in priority order, one job at a time, in one loop (`JobProcessor.cs:51-60`; `docs/pipeline-contract.md`, "Worker rules"). No parallel jobs.
- The queue port has `Enqueue`, `Claim`, `Renew`, `Complete`, `Abandon`, `Release`, `Poison`, `IsEmpty` (`Ports.cs:90-126`). Postgres claims with `FOR UPDATE SKIP LOCKED` per lane (`PostgresProcessingQueue.cs:29-30`). Storage Queue uses one queue per lane (`pipeline-contract.md:66`; D50). The port cannot look up a job by item, because a Storage Queue cannot (D50).
- `capture_steps` is append-only, has an auto id used for ordering (`PostgresStepStore.cs:36` orders by `Id`; index `(item_id, id)` at `SquirrelDbContext.cs:83`; column type not checked), and cascades on item delete (`StepHistory.cs:36-41`). It holds step results only: no status transitions, no non-step events. A reprocess adds new rows; it does not replace old ones.
- A finished item is skipped unless the job is a reprocess (`JobProcessor.cs:97`).
- Azure is capture-only (D47). `capture_steps` and `queue_jobs` exist only on PostgreSQL. The worker refuses Cosmos (`WorkerSetup.cs:16-19`). So every option below runs on the self-hosted target only. On Azure no behaviour fires. This follows D47 and is not a new loss.
- The only outbound HTTP client in the worker is the fetch handler, with SSRF rules (`GenericHttpFetch.cs:37-60`). A webhook call is a second outbound path and needs its own guard **[assumption: the fetch rules do not transfer as they are]**.
- The repo has no "webhook" code. The only mentions are in research notes (grep of `src`, `docs`, `DESIGN.md`).

## 3. Options

### Option 1: a queue per behaviour (lanes and kinds, D50, D51)

**What it is.** Each behaviour is a `kind` of queue job (for example `webhook`, `notify`). When an item reaches a point (captured, summarised), core enqueues one job per subscribed behaviour for that item. A worker loop claims the job by lane and runs the behaviour. The plan per item (D51) lists the behaviours, or a config list names them.

**What changes in the code.**
- Ports: none new. `IProcessingQueue` already carries `kind` and `lane`. Core needs a "behaviour registry" that maps a kind to a handler and a trigger point **[new type]**.
- Contract: `pipeline-contract.md` says "No other kind exists yet" (line 39). Define each kind there first (CLAUDE.md: contract first). The message has no payload field today, so a webhook that needs the event name or the summary reads the item by id. A new optional `payload` or `event` field is a contract change and must be optional.
- Worker: `JobProcessor.HandleAsync` poisons unknown kinds (`JobProcessor.cs:76-82`). It would dispatch by kind instead. One loop, one job at a time, so a slow webhook blocks the pipeline lane unless it uses its own lane. `Worker:Lanes` priority already lets pipeline work win.
- Adapters: Postgres and Storage need no change (kind and lane already work). Storage Queue is not used by the worker (D47), so only Postgres matters in practice.
- Migrations: none. `queue_jobs` has `kind` and `lane` columns (`PostgresProcessingQueue.cs:18`).
- Who enqueues: `PipelineRunner` (end of run) or `JobProcessor`. Enqueue and status write are two writes in two stores. A crash between them loses or doubles the job. The existing sweep covers only `captured` items (D19, D50) **[assumption: not checked for other statuses]**, so a lost behaviour job is not recovered by it.

**Cost.** Smallest of the three **[assumption: estimate, not measured]**. Reuses retry, back-off, lease renewal, poison store and lane priority (`JobProcessor.cs`).

**Risks.**
- Each job is "at least once". A behaviour must be idempotent (same rule as handlers, `IHandler.cs` summary).
- No per-item view of "which behaviours ran". The queue forgets completed jobs. History needs a separate record, for example a `capture_steps` row per behaviour run **[assumption: the step store would need a `kind` or the step name `webhook:<name>`]**.
- Fan-out is decided by core at enqueue time, so a behaviour added later does not see items that finished earlier.
- `IsEmpty` gates the sweep (D50). Many behaviour jobs delay the sweep.

**What it rules out later.** Little. It does not stop Option 3 later: the enqueue point can become "append an event". It keeps the "one worker, one job" model, so real parallelism needs a worker change either way.

### Option 2: an actor per item that receives events

**What it is.** One actor (a stateful object with a mailbox) per item. The pipeline sends it events (`captured`, `fetched`, `summarised`). Behaviours subscribe to the actor. The actor handles one event at a time, so per-item ordering is guaranteed.

**What changes in the code.**
- This needs a runtime that keeps actors alive: a long-lived host with a place to keep state. Candidates are Orleans or Akka.NET (new dependencies) or a hand-made in-process dictionary of channels. Orleans' own docs describe grains as virtual actors with single-threaded turn-based execution (https://learn.microsoft.com/en-us/dotnet/orleans/overview) **[source read from memory of the docs; not re-fetched today]**. Dapr actors are the Azure-flavoured alternative **[assumption: not evaluated]**.
- Ports: a new "actor host" or "event publisher" port, with a self-hosted adapter. The worker today is one process and one loop (`JobProcessor.cs:51-60`), so a host would sit beside it or replace it.
- State: actor state must be durable or rebuilt. Rebuild from `capture_steps` (Option 3's log) is possible, but then the actor is a cache over a log.
- Contract: `pipeline-contract.md` needs an "events" section. The client contract does not change.
- Migrations: none if state is rebuilt from `capture_steps`. A new state table if not (additive, nullable or new table; expand/contract rules apply).
- D47 and D24: an actor runtime is a deployment concern. It must stay behind a port, or the Azure target would need an equivalent. Capture-only Azure has no actors, which is allowed.

**Cost.** Highest **[assumption: estimate]**. A new runtime or dependency, a new failure model (activation, passivation, reminders for retry), and a second way to run work next to the queue.

**Risks.**
- Two schedulers: the actor mailbox and the queue lease. They can disagree about who owns an item. D50 chose leases because per-item "has a pending job" queries are not portable.
- Actors suit many concurrent items with in-memory state. Squirrel has one user, one worker loop and no parallel jobs (`pipeline-contract.md`, "Worker rules"). The benefit (per-item ordering) is already true: one loop handles one job at a time **[reading of the worker rules]**.
- Retry, poison and back-off must be built again for behaviour calls.
- It adds a mental model on top of the queue, the blackboard and the step history.

**What it rules out later.** It makes a stateless, scale-to-zero worker harder. If a framework is chosen, the owner is tied to it. Moving to a log (Option 3) later is still possible because the log can feed the actor.

### Option 3: an event log with subscribers that keep their own cursor

**What it is.** Pipeline writes events to an append-only table. Each behaviour is a subscriber with a stored cursor (the last event id it handled). A subscriber polls for events after its cursor, handles them, and advances the cursor. Marten (event store on PostgreSQL) uses the same idea: async projections run "in a background process using an eventual consistency strategy" (https://martendb.io/events/, also cited in `processing-model-architecture.md` §3.2).

**What changes in the code.**
- `capture_steps` is close but not enough. It has an ordered id and the item id, so a subscriber can read "steps after id N" with one indexed query (`SquirrelDbContext.cs:83` index is `(item_id, id)`, so a global scan by id uses the primary key, not that index **[assumption: check the plan with EXPLAIN]**). It holds only step results, so it has no `captured` event, no status change, no tag change. It cascades on item delete (`StepHistory.cs:36-41`), so events vanish with the item, which is right for a webhook but wrong for an audit trail **[assumption: which is wanted is an owner question]**.
- Two sub-options:
  - 3a: use `capture_steps` as it is. Events are the step rows. Needs only a new table `behaviour_cursors (name, last_step_id)` (additive). No new event types. `captured` and `summarised` events are inferred from step rows and status **[assumption]**.
  - 3b: add an `item_events` table (item id, type, payload, at). The runner and the capture service write to it in the same transaction as the status change. This needs a new port (for example `IEventStore`), adapters (Postgres; in-memory for the shared suite), a migration (new table: safe for the previous release), and a contract section.
- Ports: for 3b, a new port with an adapter suite (CLAUDE.md: every adapter passes the shared suite). Azure: no adapter (D47).
- Worker: a new loop or a new job `kind` that polls subscribers. Cursors per subscriber are exact on Postgres. On a Storage Queue there is no equivalent, which is fine because pipeline work is Postgres-only.
- Delivery: at least once. A crash after the call and before the cursor update repeats the event. Behaviours must be idempotent.

**Cost.** Medium **[assumption: estimate]**. 3a is small. 3b adds a port, an adapter suite and a migration, but no new runtime.

**Risks.**
- Polling adds latency (poll interval) and load. A `LISTEN/NOTIFY` hint is possible on Postgres **[assumption: not checked]**; Storage has no equivalent.
- A failing subscriber blocks its own cursor (head-of-line blocking) unless it has a skip or dead-letter rule. The queue has poison; a cursor does not **[reading]**.
- Retention: an append-only log grows. The step table already grows with every reprocess.
- Two ways to run work (queue for the pipeline, log for behaviours) unless the pipeline is later moved to the log.

**What it rules out later.** Little. A log keeps history, so a later actor or queue can be fed from it. A cursor per subscriber means a new behaviour can replay old items, which Option 1 cannot do cheaply.

## 4. Comparison

| | 1. Queue per behaviour | 2. Actor per item | 3. Event log + cursors |
|---|---|---|---|
| New dependency | none | likely (runtime) | none |
| New port | none (a registry type) | yes | 3a none, 3b yes |
| Migration | none | maybe | additive table |
| Reuses retry, lease, poison | yes | no | no (cursor + own retry) |
| Per-item ordering | by one-loop worker | by mailbox | by event id |
| Add a behaviour later, see old items | no | no | yes (replay) |
| History of what ran | needs extra record | needs extra record | the log is the history |
| Webhook slow or down | own lane, retry, poison | own retry code | blocks its cursor unless handled |
| Fits one user, one worker | yes | over-sized **[assumption]** | yes |
| Azure (D47) | no behaviours run | no behaviours run | no behaviours run |

The three options are not exclusive. A queue can carry the delivery of events that a log records **[assumption: a hybrid is possible, not designed here]**.

## 5. Checks run

The ticket names no cheap check. I ran these read-only checks:
- `grep -rni webhook src docs DESIGN.md`: the only hits are research notes. No webhook code exists.
- Read of the queue port, the Postgres queue, the step store, the runner and the job processor for the facts in section 2.
- I did not run a database query. I have no access to the owner's data. I did not measure any cost or latency. All "Cost" lines are estimates.
- Not verified today: Orleans, Akka.NET and Dapr details, `LISTEN/NOTIFY` fit, the sweep's coverage of statuses other than `captured`.

## 6. Questions for the owner

1. **Which behaviours matter first?** Webhooks and notifications are side effects. Extra steps change the item.
   - Side effects only: Options 1 or 3 are enough; the plan stays as it is.
   - Extra steps too: they must become plan steps (a change to `PipelineSteps.InOrder`, `Contract.cs:201`). Any option needs this. It is a separate decision.
2. **Must a failing webhook affect the item status?**
   - No (recommended by the "side effect" reading **[assumption]**): needs its own failure record. Option 1 puts it in the queue's poison store; Option 3 in the cursor state.
   - Yes: the behaviour becomes a plan step.
3. **Should a new behaviour see items that finished before it existed?**
   - Yes: needs a log (Option 3), or a backfill job on Option 1.
   - No: Option 1 is enough.
4. **Do you want an audit history of events (including `captured` and status changes)?**
   - Yes: 3b (`item_events`), at the cost of a port, an adapter suite and a migration.
   - Step results only: 3a or Option 1.
5. **Is a new runtime or dependency acceptable?** Option 2 needs one. Options 1 and 3 do not.
6. **Where do behaviours run?** The self-hosted worker only (consistent with D47), or may Azure ever fire a webhook on capture? The second needs a decision to reopen D47, because the Functions host has no pipeline.
7. **Webhook safety.** Reuse the fetch SSRF rules, or allow only a configured target list? Not decided in the ticket.
