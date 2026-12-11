# Processing model research: the item and its enrichment hooks

> History note (D87): this document is a dated snapshot written when the base OS was Alpine. Alpine, `apk`, OpenRC and musl references below are history. The base OS is now Ubuntu 24.04 LTS (DESIGN.md D87).

Date: 2026-12-01. Scope: research only. No code, contract or schema changes. Issue: #14 (https://github.com/droosma/squirrel/issues/14).
Labels: **[unverified]** = not checked against a primary source. **[reading]** = my reading of source code or docs, not a documented guarantee.
This file gives options and trade-offs. It does not choose one.

## 1. The question

The owner's idea, verbatim:

> I was thinking of a "item" and we can hook certian things to it. and they will add context to the item, so other hooks can than take that context to add more of ther own context. A example. I submit a Instagram reel. one adapter picks it up, trys to get the transcript and add that context to the thing. another one picks up the comments and finds interesting related comments. in an extreme idea, a agent with instagram credentials sends a message to receive a link (something al ot of creatos do) to github or something. We could also have a adapter that takes the screenshots and sees if it can find the github itself. that type of deal. So that we can have the "item" cycle on tags and stuff for the graph persistence

Terms in this file (one term per concept):

| Term | Meaning |
|---|---|
| item | One capture (`captures` row). |
| fact | One piece of context about an item that a hook or the user added: a transcript, a comment, a link, an entity, a tag suggestion. |
| artifact | Large text in the content store (`capture_contents`), as today (D51). A fact can point to an artifact. |
| hook | A unit of work that reads facts of an item and adds facts. Today's `IHandler` is a hook with a fixed step. |
| activation | One planned or done run of one hook on one item with one set of input facts. |
| control | The part that decides which activation runs next, and when an item is done. |

## 2. Baseline: what Squirrel has today

All of this is in the code and the contracts on 2026-12-01.

| Part | Today | Source |
|---|---|---|
| Queue | Message `{ itemId, reason, fromStep?, kind?, lane? }`. `kind` null = run the plan. An unknown kind poisons the job. Lanes are claimed in priority order. One worker loop, no parallel jobs. | `docs/pipeline-contract.md` "Queue message", "Worker rules"; `JobProcessor.HandleAsync` |
| Leases | `Claim`, `Renew` (every third of `Worker:Lease`), `Complete`, `Abandon`, `Release` (attempt does not count), `Poison`, `IsEmpty`. | D29, D50; `IProcessingQueue` in `src/Squirrel.Core/Ports.cs` |
| Plan | `HandlerRegistry.Plan(item)`: for each step in `fetch`, `extract`, `summarise`, the first handler whose `CanHandle(item)` is true. "No DAG engine." | D51; `src/Squirrel.Core/Pipeline/IHandler.cs` |
| Hook declaration | `IHandler`: `Step`, `Name`, `Version`, `Configuration`, `Inputs`, `Outputs` (artifact names), `CanHandle(item)`. | `IHandler.cs` |
| Dependency logic | `ResumeIndexAsync` computes the inputs that later steps need and earlier steps do not write, and loads them from the content store. This is a small input resolver. | `src/Squirrel.Core/Pipeline/PipelineRunner.cs` |
| Artifacts | `capture_contents (item_id, name, text, updated_at)`. A save replaces the old value. No history. | `PostgresContentStore`, `SquirrelDbContext` |
| History | `capture_steps`: one row per step result, never overwritten, with `run_id` and `config_hash` (SHA-256 of name, version, configuration). | D51; `StepConfig.Hash` |
| Tags | `captures.tags` (text[], GIN index), set only by the user. The summary step stores `suggestedTags` (existing tags only) in its result and never applies them. | D39, D46 |
| Final status | `summarised`, `processed`, `needs-extractor`, `failed`, `blocked-auth`. The worker skips `captured` and `sweep` jobs for an item with a final status. | `JobProcessor.FinalStatuses` |
| Sweep | Only when the queue is empty, only for items in `captured`. | D19, D50; `Sweeper` |
| Rules | Contract first. Shared adapter suite. Azure is capture-only (D47). Expand/contract migrations. Claude Code at "ordinary individual volume". | `CLAUDE.md`; DESIGN.md "Claude subscription terms" |

So Squirrel already has three parts of the idea: hooks that declare inputs and outputs, an append-only history with handler version and config hash, and a queue with kinds, lanes and leases. It does not have: facts other than a fixed set of artifact names, activation by data, rounds after the plan ends, or a stop rule other than "the plan list ends".

## 3. Prior art

### 3.1 Blackboard architecture

- A blackboard system has three parts: knowledge sources (KS), the blackboard, and a control component. "Knowledge sources (KSs) are independent modules that contain the knowledge needed to solve the problem." "A control component makes runtime decisions about the course of problem solving and the expenditure of problem-solving resources." (Corkill, "Blackboard Systems", AI Expert 1991, http://mas.cs.umass.edu/Documents/Corkill/ai-expert.pdf)
- **Declares needs:** "Each KS knows the conditions under which it can contribute … This knowledge … is known as a triggering condition." Hearsay-II used "simple triggering-condition specifications to be followed by a more detailed procedural examination of the blackboard before activating the KS" (same source).
- **Trigger:** blackboard events: "the addition of some new information to the blackboard, a change in some existing information, or the removal of existing information" (same source).
- **Control:** "KS activations … are the active entities competing for execution resources. A KS activation is the combination of the KS knowledge and a specific triggering context." Triggered KSs give estimates: "If I am executed, I'll generate contributions of this type, with these qualities, while expending these resources." The control component ranks activations and runs the best one; "This cycle continues until the problem is solved" (same source).
- **Fit:** This is the closest match to the owner's idea: the item is the blackboard, hooks are knowledge sources, and "cycle on tags" is the control loop. It needs no framework: a facts table, an activations table and a loop in the worker. Corkill also warns that applications built this way sometimes "did not require the capabilities of blackboard systems" (same source).

### 3.2 Event sourcing (append-only facts)

- Event sourcing: "Capture all changes to an application state as a sequence of events." You can "rebuild it by re-running the events from the event log" and "determine the application state at any point in time" (Fowler, https://martinfowler.com/eaaDev/EventSourcing.html).
- .NET + PostgreSQL: Marten's event store "utilize[s] Postgresql". Inline projections run "as part of any event capture transaction". Async projections run "in a background process using an eventual consistency strategy" (https://martendb.io/events/).
- **Declares needs:** a subscriber (projection or handler) names the event types it handles. **Trigger:** a new event; each subscriber keeps a cursor (position).
- **Fit:** `capture_steps` is already an append-only log per item. Event sourcing gives replay ("what did the item know before hook X v2?") and rerun. The cost is a second model to learn (events vs current state) and projection code. Marten is a new dependency next to EF Core [reading].

### 3.3 Actor per item

- Orleans: "a grain is a virtual actor". "Actors are purely logical entities that *always* exist, virtually." "The Orleans runtime automatically instantiates grains on demand." Reminders are "a durable scheduling mechanism" (https://learn.microsoft.com/en-us/dotnet/orleans/overview).
- Dapr actors: "a simple turn-based access model"; actors "process them one at a time". The runtime keeps no timers after deactivation but persists reminders (https://docs.dapr.io/developing-applications/building-blocks/actors/actors-overview/). PostgreSQL v1 and v2 state stores support actors (https://docs.dapr.io/reference/components-reference/supported-state-stores/). Dapr runs as an extra process (sidecar) [reading: the overview says "The service calls the actor API on the sidecar"].
- Durable Entities: "a single entity runs operations serially, one after another". An entity id is entity name + entity key (https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-entities). Self-hosted storage without Azure: the MSSQL provider ("no Azure connectivity is required"); PostgreSQL is not in the provider list (https://learn.microsoft.com/en-us/azure/durable-task/common/durable-task-storage-providers).
- Akka.NET persistence: events go to a journal, and "journaled messages are replayed to that actor so that it can recover internal state" (https://getakka.net/articles/persistence/architecture.html).
- Proto.Actor (.NET) has clustering (https://github.com/asynkron/protoactor-dotnet). Its virtual-actor ("grain") docs were only reachable on a preview mirror [unverified].
- **Declares needs:** nothing declarative. The actor's code receives messages (`Captured`, `FactAdded`) and decides. **Trigger:** a message to the item's actor; serial per item.
- **Fit:** The useful idea is "one item = one serial mailbox", which removes races between hooks on one item. Squirrel already gets this for free: one worker loop runs one job at a time. A framework (silo, sidecar, journal) adds a process and a storage provider to a single-user LXC (D32) [reading].

### 3.4 Workflow engines

- Temporal: a workflow "has to make the same decisions when given the same history"; the worker "replays the Event History step by step" (https://docs.temporal.io/workflows). Official .NET SDK: https://github.com/temporalio/sdk-dotnet. Self-hosted persistence: Cassandra, MySQL, PostgreSQL 13.18–16.6; SQLite "only for development and testing" (https://docs.temporal.io/temporal-service/persistence).
- Durable Task / Durable Functions: see 3.3 for providers. DESIGN.md already rejected "Durable Functions orchestration" because "the pipeline shape is tied to Durable Functions".
- **Declares needs:** code, not data. The workflow function calls activities in order. **Trigger:** a start call or a signal.
- **Fit:** Strong for long, fixed, multi-step flows with waits (for example "wait for a DM reply for 3 days"). Weak for "any hook that can add something may run": the workflow author must write every branch. Temporal is one more always-on server (D8 asks for near-zero idle cost; at home the cost is RAM and operations, not money) [reading].

### 3.5 Rule engines and data-driven activation

- NRules: "an open source production rules engine for .NET, based on the Rete matching algorithm". "Rules are authored in C# using internal DSL." (https://github.com/NRules/NRules). Rete matches rule conditions against a set of facts and fires rules whose conditions match [reading; Forgy's 1982 paper was not fetched].
- Dagster assets: "code version … represents the version of the code that computes an asset". Dagster derives a data version "by hashing a code version together with the data versions of any input assets". An asset is "Unsynced" when its code version changed, its dependencies changed, or a parent's data version changed. If a parent's data version did not change, a child does not rerun (https://dagster.io/docs/guides/build/assets/asset-versioning-and-caching).
- Bazel: the action cache is "a map of action hashes to action result metadata"; "Each action has inputs, output names, a command line, and environment variables" (https://bazel.build/remote/caching).
- **Declares needs:** a condition over facts (Rete), or named inputs (Dagster, Bazel). **Trigger:** a fact change that makes a condition true, or a changed input hash.
- **Fit:** The Dagster/Bazel key (code version + input versions) is the idempotency key that Squirrel's `config_hash` already half-builds. A full Rete engine is more than one user needs; a SQL query "which hooks have all inputs and no activation with this key" does the same job at this scale [reading].

### 3.6 Enrichment pipelines in real products

- **Karakeep** (read at commit `c95ec8a`, https://github.com/karakeep-app/karakeep/tree/c95ec8a7264289e7fd021a286f4ffb109bf689fd). One queue per kind of work: `link_crawler_queue`, `low_priority_crawler_queue`, `openai_queue`, `embeddings_queue`, `video_queue`, `feed_queue`, `asset_preprocessing_queue`, `webhook_queue`, `rule_engine_queue` and others (`packages/shared-server/src/queues.ts`). The crawler queue builds "a stable, payload-derived idempotency key". The rule engine has events (`bookmarkAdded`, `tagAdded`, `tagRemoved`, `addedToList`, `favourited`, `archived`), conditions (`urlContains`, `titleContains`, `hasTag`, `and`, `or`, …) and actions (`addTag`, `removeTag`, `addToList`, `downloadFullPageArchive`, …) (`packages/shared/types/rules.ts`). AI tagging calls `RuleEngine.triggerOnEvent` with `tagAdded` events (`apps/workers/workers/inference/tagging.ts`). The rule `addTag` action inserts the tag row directly and does not call `triggerOnEvent`, so a rule does not start other rules [reading of `packages/trpc/lib/ruleEngine.ts`]. Tags carry `attachedBy` `ai` or `human` (`packages/db/schema.ts`).
- **Apache Tika:** a parser declares "the set of media types supported by this parser" (`getSupportedTypes`, https://tika.apache.org/3.0.0/api/org/apache/tika/parser/Parser.html). `AutoDetectParser` "will automatically determine the type of the incoming document" (https://tika.apache.org/3.0.0/parser.html).
- **Unstructured:** `partition` uses `libmagic` "to automatically determine the file type and invoke the appropriate partition function"; output is elements with metadata (https://docs.unstructured.io/open-source/core-functionality/partitioning).
- **Huginn:** "Huginn's Agents create and consume events, propagating them along a directed graph" (https://github.com/huginn/huginn).
- **n8n:** "Triggers start a workflow in response to specific events"; actions "manipulate data" (https://docs.n8n.io/workflows/components/nodes/).
- **Fit:** Tika and Unstructured show activation by content type: a hook declares which input kinds it reads. Karakeep shows per-kind queues, idempotency keys, rules, and one explicit loop guard. Huginn and n8n are user-wired graphs; the owner's idea wants hooks to find their own work, so the wiring is closer to Tika than to n8n [reading].

### 3.7 Knowledge-graph enrichment loops and provenance

- GraphRAG: "we process each text-unit to extract entities and relationships out of the raw text using the LLM"; "entities with the same title and type are merged"; then the LLM writes "a short summary that captures all of the distinct information from each description" (https://microsoft.github.io/graphrag/index/default_dataflow/). This is name-and-type entity resolution, the simplest kind.
- Apache AGE: "a PostgreSQL Graph database", "Apache AGE is now compatible with PostgreSQL 16!" (https://age.apache.org/). Already an option in issue #19.
- W3C PROV-O: Entity, Activity, Agent; "Generation is the completion of production of a new entity by an activity"; "Usage is the beginning of utilizing an entity by an activity"; derivation is "a transformation of an entity into another" (https://www.w3.org/TR/prov-o/). Squirrel's fact = entity, activation = activity, hook + version = agent.

### 3.8 Summary

| Pattern | How a hook declares needs and output | Trigger | Fit for one user, .NET + Postgres, near-zero cost |
|---|---|---|---|
| Blackboard | Triggering condition over the board; contribution estimate | Board change; control ranks activations | High. Tables + a loop. Needs a stop rule. |
| Event sourcing | Subscribed event types | New event; cursor per subscriber | Medium. `capture_steps` is close. Projections are extra code. |
| Actor per item | None (code handles messages) | Message to the item; serial | Serial-per-item idea: already true. Frameworks: extra process. |
| Workflow engine | Code (activity calls) | Start or signal | Low for open-ended enrichment; good for long waits. Extra server. |
| Rules / assets | Conditions (Rete) or named inputs + code version (Dagster, Bazel) | Condition true, or input hash changed | High for the key and staleness idea; full Rete is more than needed. |
| Products (Karakeep, Tika, Unstructured, Huginn, n8n) | Queue per kind; media types; user-wired graph | Event or content type | Karakeep's loop guard and `attachedBy` transfer directly. |
| KG loops | Extraction hook output = entities, relations | New text unit | Defines the last stage (facts to graph). |

## 4. Design questions and options

Each question lists options, trade-offs, and what changes in Squirrel. "Stays" lists the parts that need no change.

### Q1. The item's context model

| Option | Shape | For | Against |
|---|---|---|---|
| **1A. Typed facts with provenance** | New table `item_facts (id, item_id, type, key, value jsonb, artifact_name?, activation_id, confidence?, created_at, superseded_by?)`. Types are a closed list in the contract (`transcript`, `comment`, `link`, `entity`, `tag-suggestion`, …). | Queryable by type ("items with a `link` to github.com"). Provenance per fact. Facts can be superseded, not overwritten. Fits blackboard and rules. | The contract must list each fact type and its `value` shape. More rows. |
| **1B. Free JSON document** | One `context jsonb` column on `captures` (or one row per item in a new table); hooks merge keys into it. | Least schema work. Easy to read whole. | No provenance per key unless each key stores it. Concurrent merges need care. Hard to tell "new" from "changed". `captures` grows, but list reads already skip `text` and `steps` (D51), so it can skip `context` too. |
| **1C. Graph of nodes and edges** | Facts are nodes; edges like `derived-from`, `mentions`, `same-as`; items are nodes too. Tables (`nodes`, `edges`) or Apache AGE. | Matches the later knowledge graph (#19). Cross-item links are native. | Heaviest model for per-item enrichment. AGE support for PostgreSQL versions must match the Alpine package [unverified]. |
| **1D. Artifacts as facts** | Keep `capture_contents`; add metadata columns (type, activation id, version) and keep old values instead of replacing them. | Smallest step from today. | `(item_id, name)` key means one value per name; many comments or links need names like `comment/17`. Still no typed query. |

In Squirrel:
- 1A: new table and EF migration (additive, safe for the previous release). `IFactStore` port with the shared adapter suite (PostgreSQL and in-memory only; Azure has no pipeline stores, D47). `PipelineContext` gets `Facts`. Contract: a new "Facts" section in `docs/pipeline-contract.md`; `GET /api/captures/{id}` could return facts (client contract v4) or not at first.
- 1B: one nullable column; contract lists known keys. `ICaptureStore.UpdatePipelineAsync` gets a field.
- 1C: new tables or an extension install step in the Proxmox installer (D34).
- 1D: expand: add columns with defaults and a new key; contract: drop "replacing older values" in a later release.
- Stays in all: `capture_steps` as the run log; `captures` user fields; the artifact names `page.html`, `page.json`, `text`, `title`.

### Q2. Versioning and provenance

What to record per fact: hook name, hook version, config hash (exists), run or activation id (run id exists), input fact ids, confidence, time.

| Option | Shape | For | Against |
|---|---|---|---|
| **2A. Provenance on each fact** | Columns on `item_facts` (Q1A). | One query answers "where did this come from". | Repeats hook data on many rows. |
| **2B. Facts point to an activation row** | New `hook_activations (id, item_id, hook, version, config_hash, input_hash, inputs jsonb, status, attempts, cost, started_at, finished_at)`; facts store `activation_id`. `capture_steps` stays the client-visible result log, or becomes this table (expand/contract). | One row per run holds the key and the inputs. PROV-O shape: fact `wasGeneratedBy` activation, activation `used` facts. | Two tables to keep in step with `capture_steps` during the migration. |
| **2C. Full lineage graph** | Explicit `derived-from` edges between facts. | Answers "which facts depend on transcript v1" for reruns. | More writes; only needed when reruns must cascade. |

Confidence: a hook can give a number (LLM self-rating, OCR score) or nothing. A number from an LLM is not calibrated [reading]. Options: store raw confidence only; store a coarse level (`low`, `medium`, `high`) defined per hook; or store none and use user confirmation as the only signal.

In Squirrel: `StepConfig.Hash` stays. `CaptureStep` keeps `runId` and `configHash`. 2B adds `inputHash` (hash of the ids or content hashes of input facts) next to them.

### Q3. Activation: how a hook knows it can run

| Option | Hook declares | Control does | For | Against |
|---|---|---|---|---|
| **3A. Static plan, extended** | `Step` + `CanHandle(item)` as today; more steps (`transcribe`, `comments`, `ocr`, `links`, `entities`). | Registry builds the list; runner runs it in order. A step whose inputs are missing is skipped, not a stop. | Smallest change. Easy to test and to read. | No loop: a link found by OCR cannot start a fetch of that link unless that step is later in the list. The order is fixed in code. |
| **3B. Declared inputs and predicates (blackboard)** | `Requires` (fact types), optional predicate over facts and tags (for example `link.host == "github.com"`), `Produces` (fact types), cost class. | After each activation: find hooks whose inputs exist and whose activation key is new; rank (cost, priority); run the best one; repeat until none (Q4). | Matches the idea. New hooks join without editing a plan. `ResumeIndexAsync` and `Inputs`/`Outputs` already think this way. | Harder to predict the order. Needs the stop rules of Q4. Debugging needs the activation log. |
| **3C. Subscriptions to fact types (event log)** | `Subscribes` (fact types). | Each new fact is an event; each subscribed hook gets a job (its own `kind` or lane) and keeps a cursor. | Hooks are independent; per-hook lanes and retries come for free from D50. | Many jobs per item; a hook that needs two facts (transcript AND comments) must wait or join. Cursors are a new concept. |
| **3D. Planner (LLM) picks hooks** | A text description of each hook. | An LLM call reads the facts and returns the next hooks. | Handles "creative" moves (for example, "look for a link in the bio"). | Costs a Claude call per round. Non-deterministic. Untrusted facts (comments, transcripts) go into the planner, so prompt injection can steer it toward risky hooks (D21). Must not decide approval gates. |

In Squirrel:
- 3A: `PipelineSteps.InOrder` grows; contract step table grows; `fromStep` values grow. Status rules change: a missing input is "skipped", not `needs-extractor`.
- 3B: `IHandler` gains `Requires`/`Produces` (fact types) and a predicate; `Step` becomes optional or a group name. `HandlerRegistry.Plan` becomes `HandlerRegistry.Ready(item, facts, activations)`. The runner loop changes from `foreach plan` to `while ready`. Queue: unchanged (one `pipeline` job per item), or a new `kind` `enrich` for a round that starts later (cool-down, approval).
- 3C: queue message gains `hook` (or uses `kind` = hook name) and optional `factId`; contract rule "unknown kind poisons" stays useful for a worker of an older release. The Storage Queue adapter must still pass the shared suite for the message shape, even though Azure never runs these kinds.
- 3D: a new hook type (planner) on the Claude Code path; same flags as D46.

### Q4. Cycles and termination ("the item cycles on tags")

The loop must stop. These rules can combine:

| Rule | How | Prior art |
|---|---|---|
| **Fixpoint** | Stop when no hook has a ready activation with a new key. | Blackboard "until the problem is solved" (Corkill) |
| **Activation key** | `hash(hook name, version, config hash, sorted input fact hashes)`. An activation with a done key never runs again; a new hook version or a new input makes a new key. | Dagster code/data version; Bazel action hash; Karakeep crawl idempotency key |
| **Budget per item** | Maximum rounds (depth), maximum activations, maximum Claude calls, maximum third-party requests per item. When the budget is spent, the item stops with a visible reason. | Corkill: control decides "the expenditure of problem-solving resources" |
| **Cool-down** | A hook may not run again on the same item within N hours, even with a new input. A delayed job (`visible_at`, as `Abandon`/`Release` use today) holds the next round. | Durable "run later": Orleans reminders, Dapr reminders (3.3). No direct prior art for per-hook cool-down found [reading] |
| **No re-entry from derived tags** | Facts or tags written by hooks do not trigger tag rules; only user tags or capture do. | Karakeep rule actions do not call `triggerOnEvent` [reading] |
| **Depth label on facts** | Each fact stores `depth = max(input depth) + 1`; hooks do not run on facts deeper than K. | [reading: a standard guard for derivation chains] |
| **Human gate** | Costly or risky activations wait in `pending-approval` (Q6). The loop stops there; approval starts a new round. | n8n and Huginn make the user wire flows; here the user approves runs |

In Squirrel: the activation key reuses `StepConfig.Hash`. The worker today skips non-reprocess jobs for an item with a final status; a new enrichment round needs either a `kind` that is never skipped or a status that is not final. The sweep today handles only `captured`; a "stale sweep" (items with ready activations, or hooks with a new config hash) would follow the same "only when the queue is empty" rule (D50).

### Q5. Concurrency, ordering, failures and reruns

**Ordering per item:**

| Option | How | For | Against |
|---|---|---|---|
| **5A. One job per item at a time** | One `pipeline`/`enrich` job runs all ready activations of one item in a loop. | Serial per item like an actor mailbox (Dapr "one at a time", Durable Entities "serially"), with no new parts. True today: one worker loop. | A slow hook (transcription) blocks the other hooks of that item, and of other items. |
| **5B. Job per activation + per-item lock** | Each activation is a job in its lane; the worker takes a PostgreSQL advisory lock on the item id while it writes facts. | Slow hooks get their own lane; parallel workers become possible later. | Locks are PostgreSQL-only; the shared suite must define the behavior, or the lock lives in the PostgreSQL store adapter only [reading]. |
| **5C. Append-only facts, no lock** | Facts are only added; reads take the latest per key; control runs after each commit. | No lock. | Two hooks can both decide "ready" for the same activation; the key needs a unique index so the second insert fails. |

**Failures and retries per hook:** today attempts count per queue job (`Worker:MaxAttempts`, back-off, poison). Options: (a) keep per-job attempts (5A: one failing hook fails the whole round); (b) attempts per activation row (2B), so a failing `comments` hook stops only itself and the item can still reach fixpoint; (c) per-hook policy: `transient` retries with back-off, `blocked-quota` releases like today (D52), `blocked-auth` parks the hook, not the item.

**Rerun when a hook version changes:** with an activation key, a query finds items whose last activation of hook H has an old config hash. Options: (a) manual (PWA "reprocess from hook H", like `fromStep`); (b) a stale sweep that queues them when the queue is empty; (c) only on the next new input. Dagster's rule applies: if the new version gives the same output hash, downstream hooks do not rerun.

### Q6. Cost and safety controls

| Control | Options |
|---|---|
| **Per-hook declaration** | Each hook declares: cost class (`free`, `network`, `claude`, `heavy` such as transcription), network scope (`none`, `public`, `credentialed`), whether it contacts a person (sends a message), and whether it needs approval. In the contract, next to the config hash table. |
| **Budget** | Per item (Q4) and per day across items (for example, Claude calls per day). The subscription rule "ordinary individual volume" (DESIGN.md "Claude subscription terms") is the hard ceiling; a loop that multiplies Claude calls per item works against it. |
| **Rate limits** | Per host, as `GenericHttpFetch` does (2 s between requests, D45). Lanes per cost class (D50) let `claude` and `heavy` run after cheap hooks. |
| **Approval gates** | Activation status `pending-approval`; the PWA lists them; approval queues a job. Options: approve each activation; approve a hook per item; approve a hook for a source type always. The gate decision never comes from an LLM that read untrusted facts. |
| **Credentials and third parties** | Credentialed hooks run as a separate service user that alone reads the credential, like `squirrel-worker` alone reads the Claude token (D54). Instagram's terms bar automated collection without permission (https://help.instagram.com/581066165581870; exact wording not rendered to the fetcher [unverified]). DESIGN.md parks Instagram reels until "a legal and technical review". A hook that sends DMs as the owner is in that review's scope. |
| **Sandbox for agent hooks** | The D21/D46 pattern: content on stdin, empty temp folder, `--tools ""`, no settings, no MCP. An agent hook that needs tools (browse, message) breaks that pattern; options: a separate LXC or user with nftables egress rules (D54), an allow-list of tools, and a time and cost limit per activation. |

### Q7. From facts to tags to the graph

| Option | How | For | Against |
|---|---|---|---|
| **7A. Facts stay suggestions** | Hooks write `tag-suggestion` and `entity` facts. The user confirms in the PWA; only then does a tag land in `captures.tags`. | Same as D39/D46 today. No tag sprawl (Karakeep #111, cited in D39). | The user must act; the "cycle on tags" needs a user step per round. |
| **7B. Auto-apply above a threshold** | Tags from hooks land in `captures.tags` with a source (`attachedBy` `user` or `hook:<name>`), like Karakeep's `ai`/`human`. Only existing tags; threshold per hook. | The loop runs without the user. The user can filter or remove hook tags. | Contract change: tags become objects or get a parallel list (client contract v4, expand/contract). Hook tags must not trigger further rules (Q4). |
| **7C. Graph first** | Entities are nodes with ids; resolution merges by normalized name + type (GraphRAG style), then by URL (a GitHub repo URL is a strong key); tags are a projection of confirmed entities. | Direct path to #19 and #18 (query port). | Entity resolution errors spread across items; needs an undo. Heaviest. |

Entity resolution options, cheapest first: exact normalized key (URL, `owner/repo`); name + type (GraphRAG); embeddings + threshold (pgvector, #19); LLM judge for close pairs; user merge in the PWA.

## 5. Three candidate shapes and the Instagram example

The options combine. Three shapes span the range. None is a recommendation.

Hooks for the example (all hypothetical): `InstagramMeta` (public page metadata, D41 says to test this from the home server), `Transcribe` (needs the audio; downloaders "break Instagram's terms", DESIGN.md Parked), `Comments` (needs page or API access; same review), `Ocr` (on a shared screenshot, issue #12), `LinkFinder` (regex + Claude over text facts), `GitHubRepo` (GitHub public API, cheap), `Entities` (Claude), `AskCreator` (agent with Instagram credentials that sends a DM).

### 5.1 Shape A: "Plan plus" (3A + 1D + 5A + 7A)

The plan grows to `fetch → meta → transcribe → comments → ocr → links → follow-links → summarise → entities`. `CanHandle` and missing inputs skip steps.

1. `GenericHttpFetch` on instagram.com: likely `needs-extractor` today (login page). In Shape A, `InstagramMeta` runs instead for `sourceType` `instagram`: artifacts `meta.caption`.
2. `Transcribe`, `Comments`: skipped (no audio, no access) until the review allows them.
3. `Ocr`: runs only if the share had a screenshot: artifact `ocr.text`.
4. `LinkFinder` over caption + OCR text: artifact `links` (`github.com/x/y`).
5. `GitHubRepo` on each link: artifact `repo.json`.
6. `Summarise` over all text, then `Entities`: suggestions.
7. Stops at the end of the list. `AskCreator` is not in the plan. A DM reply would need a new capture or a manual reprocess.

Changes: more steps and artifact names in the contract; skip semantics; content store keeps one value per name. Stays: queue, leases, runner loop, `capture_steps`, statuses.

### 5.2 Shape B: "Blackboard on PostgreSQL" (1A + 2B + 3B + 4 keys/budget/gates + 5A or 5B + 7A or 7B)

Facts table, activations table, hooks declare `Requires`/`Produces`, control loop in the worker.

| Round | Ready activations (key is new) | New facts |
|---|---|---|
| 0 | capture | `url` (instagram), `note`, `screenshot` (if shared) |
| 1 | `InstagramMeta(url)`, `Ocr(screenshot)` | `caption`, `ocr-text` |
| 2 | `LinkFinder(caption, ocr-text)` | `link: github.com/x/y` (depth 2) |
| 3 | `GitHubRepo(link)` | `repo` (name, description, README text artifact) |
| 4 | `Summarise(caption, ocr-text, repo)`, `Entities(...)` | `summary`, `entity: x/y (software)`, `tag-suggestion: rust` |
| — | `AskCreator(url)`: declared `credentialed`, `contacts-person` → `pending-approval` | none until approved |
| — | `Transcribe`, `Comments`: no input or disabled by policy | none |

Stops at fixpoint (no new key), or at the item budget, or at the approval gate. If the owner later adds a tag `rust` by hand, no hook requires `tag` facts at depth 0, so nothing reruns unless a hook declares it. If `AskCreator` is approved and the reply holds a link, round 5 runs `GitHubRepo` with a new input hash; the old activation is not repeated.

Changes: `IHandler` (or a new `IHook`) gains fact declarations and a policy; new tables `item_facts`, `hook_activations`; new port(s) with the shared suite (PostgreSQL, in-memory); worker loop; a `kind` `enrich` for later rounds; a PWA list for approvals; the item gets an enrichment state separate from `status`. Stays: queue port and adapters, leases, lanes, `capture_steps` during expand/contract, statuses for the core pipeline.

### 5.3 Shape C: "Event log with subscribers" (1A + 3C + 5B or 5C)

Each new fact is an event in `item_facts` (append-only). Each hook subscribes to fact types and gets its own job (`kind` = hook name, lane by cost class).

1. Capture → events `url`, `screenshot` → jobs `InstagramMeta`, `Ocr` (lane `cheap`).
2. `caption` event → job `LinkFinder`. `ocr-text` event → a second `LinkFinder` job; with the activation key, the second one runs only if the input set changed (or `LinkFinder` declares a short wait to join both).
3. `link` event → `GitHubRepo` (lane `cheap`) and `AskCreator` (lane `gated`, which no worker claims until approval moves it).
4. `repo` event → `Summarise`, `Entities` (lane `claude`).
5. Stops when no subscriber has unprocessed events for the item, plus the budget and depth rules.

Changes: queue message gains `hook` and `factId` (optional fields, so old messages stay valid); per-hook cursors or "processed" markers; per-item lock (5B) or a unique activation key (5C); more jobs. Stays: queue port operations, lanes, leases, `Release` for quota, the poison rule for unknown kinds.

### 5.4 Where actors and workflow engines fit in these shapes

- Actor per item: Shape B with 5A already gives "one serial mailbox per item". A framework (Orleans, Dapr) would replace the queue and leases, which D29/D50 built and the shared suite covers.
- Workflow engine: fits one hook with a long wait (`AskCreator`: send, wait days for a reply, parse). That wait can also be an activation in `waiting` state that a timed job checks, with no engine.

## 6. Open points to check before a design decision

- Fact types and value shapes for the first hooks (`caption`, `ocr-text`, `link`, `repo`, `entity`) and whether clients see them (client contract v4) or only the worker.
- Whether `capture_steps` becomes the activations table (expand/contract) or both live side by side.
- Item status vs enrichment state: one field or two in the client contract.
- Instagram legal and technical review (DESIGN.md Parked) before `Transcribe`, `Comments` or `AskCreator`.
- Apache AGE on the Alpine PostgreSQL package [unverified].
- Proto.Actor virtual-actor docs on the official site [unverified].
