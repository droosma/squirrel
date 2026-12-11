# Design and plans review, 2026-12-03

> History note (D87): this document is a dated snapshot written when the base OS was Alpine. Alpine, `apk`, OpenRC and musl references below are history. The base OS is now Ubuntu 24.04 LTS (DESIGN.md D87).

Scope: `origin/main` at `22886ef` (the local checkout was at `1e7e641`, 44 commits behind). Docs: CLAUDE.md, DESIGN.md (D1–D60), PROGRESS.md, README.md, CHANGELOG.md, `docs/capture-contract.md`, `docs/pipeline-contract.md`, `docs/research/`. Local only: `.factory/plans/*.toml`, `HANDOFF.md` (git-ignored). GitHub: the open issues and the closed issues that DESIGN.md cites.
Read-only review. No code, issue or doc was changed.

Line numbers are for `origin/main` at `22886ef`. Code paths are relative to the repository root.

## Findings

| Id | Severity | Title | Source |
|---|---|---|---|
| F1 | High | DESIGN.md still describes an Azure pipeline that D47 removed | DESIGN.md:27-47, 61, 65-66, 82-90, 127, 188, 244 vs D47 (136) |
| F2 | High | The jsonb steps contraction never started; issue #23 skips a step | DESIGN.md:140, pipeline-contract.md:165-167, `PipelineRunner.cs:182-184`, `JobProcessor.cs:199`, #23 |
| F3 | High | Docs and issue #5 say "not deployed, fake login only"; the plans say an owner instance runs | PROGRESS.md:18-21, 26; DESIGN.md:4; #5; `release-0.2.0.toml:1,30`; `release-0.5.0.toml` |
| F4 | Medium | Nine design questions are closed as completed with no option chosen | DESIGN.md:229-234, 241, 247-249; #13 #14 #15 #16 #22 #24 #31 #42 #43 |
| F5 | Medium | The client contract changed three times without the new `schemaVersion` it demands | capture-contract.md:4, 350, 428, 443-447 |
| F6 | Medium | Open feature issues have no acceptance criteria, no proof rule and wrong or missing dependencies | #11 #12 #17 #18 #19 #20 #21 #5 #23 |
| F7 | Medium | D23 (the exit from the Claude subscription) is "built right after v1", not built and has no issue | DESIGN.md:75, 218 |
| F8 | Medium | Reprocess has no server-side guard: each POST is one more pipeline run | `CaptureService.cs:93-101`, pipeline-contract.md:82 |
| F9 | Low | PROGRESS.md and HANDOFF.md are first-read files and both are stale | CLAUDE.md, PROGRESS.md:3, 26; HANDOFF.md |
| F10 | Low | Small drift between decisions, contracts and code | list in the section |

---

### F1. DESIGN.md still describes an Azure pipeline that D47 removed (High)

D47 (DESIGN.md:136): "Azure is a capture-only target ... The pipeline, content store and later graph/vector stores are self-hosted only."

These parts still say the opposite, with no "superseded" mark:

- Architecture diagram (DESIGN.md:27-47): the pipeline worker is an "Azure Container Apps Job", the store is "Cosmos DB for NoSQL + Blob for large text".
- D9 (61) "large text in Blob Storage"; D13 (65) Container Apps Job host; D14 (66) "The whole pipeline runs in that container".
- Deployment targets table (89): "Pipeline worker | Native service | Container Apps Job (D13)".
- D45 (127): "Cosmos has no content store yet (Blob later, D9)".
- Code and contract repeat the old text: `src/Squirrel.Worker/WorkerSetup.cs:19` ("large text goes to Blob Storage later (D9)"), capture-contract.md:323 ("large text in Blob Storage on Azure").
- Parked table (244): knowledge store options include "Cosmos DB vector search". Issue #19 says "Cosmos is out". Rejected alternatives (188): PostgreSQL Flexible Server "can return for the v2 graph", which D47 excludes.
- Header (4): "The Azure target is parked until the user is happy with Squirrel locally." D47 changed "parked" to "capture-only".

D10 has this problem solved correctly: D35 (97) says "This replaces `provider:userDetails` in D10".

Risk: CLAUDE.md tells every agent to read DESIGN.md first. The graph work will read D9, D13 and the Parked row as live options.

Fix direction: mark D9, D13, D14 and the diagram "superseded by D47 for the pipeline"; correct lines 127, 188, 244, `WorkerSetup.cs:19` and capture-contract.md:323.

### F2. The jsonb steps contraction never started; issue #23 skips a step (High)

- D51 (DESIGN.md:140): "The next release stops writing jsonb; a later one drops it."
- pipeline-contract.md:165: `captures.steps` is written "in this release". Line 167: "A later release stops writing the jsonb column, and a release after that drops it."
- `capture_steps` shipped in v0.1.0 (the tag holds migration `20261129145621_StepHistory`). Releases v0.2.0, v0.3.0, v0.4.0 and v0.4.1 followed.
- The code still writes both shapes: `src/Squirrel.Core/Pipeline/PipelineRunner.cs:182-184` (`steps.AddAsync` and `i.WithStep(record)`).
- The worker still reads the old shape: `src/Squirrel.Core/Pipeline/JobProcessor.cs:199` (`LastError` reads `item.Steps`). `CaptureService.cs:86` reads `item.Steps` when there is no step store (Azure).
- `SquirrelDbContext.cs:11` says "legacy, written until the contract release". No release is named.
- Issue #23 says only: "Remove the old column two releases after the release that added `capture_steps`." By that text the column is overdue. But a drop now breaks the rule in CLAUDE.md: the stop-writing release must come first, and the reads above must move first.

Gaps in #23: no acceptance criteria, no two-step split (stop writing and move the reads in release N, drop in N+1), no proof rule (rollback test from N to N-1).

Why it matters now: the graph work adds a second expand/contract change on the same tables. Two half-done contractions on `captures` and `capture_steps` make each rollback harder to reason about.

### F3. Deployment state: docs and #5 contradict the plans (High)

The docs say:

- PROGRESS.md:18 S1b "deferred to S4"; :20 S3 "Not run on real Proxmox yet"; :21 S4 "parked (production deployment, later)"; :26 G1 "Waiting for the user to switch to public".
- Issue #5: the web host "has run only with the fake login so far".
- DESIGN.md:4: Azure parked "until the user is happy with Squirrel locally".

The plans say:

- `.factory/plans/release-0.2.0.toml:1,30`: "v0.2.0 and the real install on pve-dev", task "Install v0.2.0 on pve-dev as the owner's instance (... GitHub login)".
- `.factory/plans/release-0.5.0.toml` (Value) and issue #166: "The owner's instance on potato (guest 9101) needs displayTitle and the review fixes."
- `.factory/plans/instagram-caption.toml:4`: "Live item on ... (guest 9101)".
- DESIGN.md:161 says the repository is public, and five releases exist (`gh release list`).

So S3, S4 and G1 look done, and #5 looks at least half done (GitHub login). **Not confirmed**: I did not connect to the host. The Microsoft login state is unknown.

Gaps in #5: no acceptance criteria. If only the Microsoft login is open, the issue must say so, or close.

### F4. Nine design questions are closed with no option chosen (Medium)

DESIGN.md names an issue as the tracker for each of these open choices. Each issue is closed as COMPLETED (all on 2026-12-02), because its task was "write an options note, do not pick an option":

| Issue | Topic | DESIGN.md |
|---|---|---|
| #13 | RSS interest filter | 229 "The filter design is open" |
| #14 | Per-item behaviours (actor, queue, event log) | 230 "Design open" |
| #15 | Rendered page from the extension | 233 "No option chosen" |
| #16 | Second share of the same URL | 232 "No option chosen" |
| #22 | Harvesting agent | 247 "no option chosen" |
| #24 | Old items lack the `text` artifact | 249 "The owner's decision" |
| #31 | Local development | 234 "No option chosen" |
| #42 | Extractor port | 241 |
| #43 | Email forward | 248 "no option chosen" |

DESIGN.md:222 says "The issue tracks the work". No open issue tracks the decisions now.

Two of them block the graph work: #14 (it is the same question as "dynamic processors") and #16 (see the graph section, "Duplicate URL").

### F5. The client contract changed without a new `schemaVersion` (Medium)

capture-contract.md:4: "Change it only with a new `schemaVersion`."

Contract v3 shipped in v0.1.0 (the tag's file starts "# Capture contract v3"). After that, these changes went in under the "(v3)" label:

- `links` on the item (443, D59, v0.4.0).
- `suggestedTags` on the list item (447, D39 amendment, v0.4.0).
- `displayTitle` (444, D60, unreleased) and a new search field (234).
- `fromStep` value `links` (350, 368).

All are additive, so no client broke. But the rule as written was not followed, and `schemaVersion` describes request bodies and the stored shape (432-433), not responses.

The graph work adds more response fields and probably new endpoints. Decide first: either "additive response fields need no new version" (then change line 4), or call the next change v4.

### F6. Open feature issues: no acceptance criteria, wrong or missing dependencies (Medium)

None of #11, #12, #17, #18, #19, #20, #21 has acceptance criteria, a test plan or a proof rule. The factory template asks for all three (compare #166).

| Issue | Problem |
|---|---|
| #19 Knowledge store | Three large topics in one issue (graph, vectors, entity resolution). Lists Neo4j as an option; the owner's direction is PostgreSQL (not yet in DESIGN.md). Label `v2`, but the work is "next". No link to the dynamic-processor design. |
| #18 Query port | "Can come before the knowledge store." True only for item search. The tool shapes depend on the graph model. Dependency on #19 is not stated either way. |
| #20 Digests, TTS | Depends on #19: stated in prose, not as a blocker. |
| #21 Podcast timestamps | "Needs the podcast extractor." No issue exists for it: #42 covered GitHub, arXiv and Reddit and is closed. |
| #11 YouTube | Needs binary audio. The content store holds "one text per item and artifact name" (pipeline-contract.md:132). Needs an egress rule change (D54) and the terms decision that `docs/research/instagram-enrichment.md` also waits for. None is listed as a blocker. |
| #12 OCR | Depends on image capture, which "is not built yet" and has no issue. |
| #5, #23 | See F3 and F2. |

No open issue exists for the design of the graph and the dynamic processors. #14 held that question and is closed (F4).

### F7. D23 is stale (Medium)

D23 (DESIGN.md:75): "The `FoundryLlm` adapter is the planned exit for the Summarise step, built right after v1."
No `Foundry` code exists (search of `src/`), and no issue exists (`gh issue list --state all --search Foundry`: none).
DESIGN.md:218 makes D23 the exit when the reading of the subscription terms changes, and sets the rule "ordinary individual volume".

Dynamic processors raise the number of Claude calls per item. The exit matters more, not less. Either open an issue for D23 or record that it is dropped and why.

### F8. Reprocess has no server-side guard (Medium)

- `src/Squirrel.Core/CaptureService.cs:93-101`: every `POST /reprocess` enqueues a job. There is no check for a job that already waits.
- pipeline-contract.md:82: the worker "always runs a `reprocess` job".
- The only guard is in the PWA (commit `fc3793e` "disable Reprocess while a job is pending"). The extension, a second tab or a retry do not have it.

Today the cost is one Claude call per extra job, for one logged-in owner. It becomes the base of "reprocess" for the graph, where one run can start more processors. Fix it before that, or state the limit in the contract.

### F9. PROGRESS.md and HANDOFF.md are stale first-read files (Low)

- CLAUDE.md: "Read `HANDOFF.md` (if present), then `DESIGN.md`, `PROGRESS.md` ...".
- PROGRESS.md:3: "Goal of this run: ... capture path end to end, no processing". The newest phase row is G1 (2026-11-30). D58, D59, D60 and five releases have no row. Line 30 says the backlog lives in the issues, so the file is history. Its header does not say so.
- `HANDOFF.md` (git-ignored, local) ends at G1 and lists S4 as not done (line 48). DESIGN.md:5 points readers to it.

### F10. Small drift (Low)

| Where | Says | But |
|---|---|---|
| D46 (DESIGN.md:128) | "summary + up to 5 tags"; "Tag suggestions are only existing tags" | D39 amendment (116): up to 3 new tags too; `Contract.cs:99-101` |
| D51 (140) | `fromStep` `fetch`, `extract`, `summarise` | `links` also (pipeline-contract.md:38) |
| D18 (70) | "a step result is keyed by item + step + handler version" | True only for the legacy jsonb (`Contract.cs:144-158`). `capture_steps` is a history (D51) |
| D60 (172) vs pipeline-contract.md:75 vs `Contract.cs:183` | "`owner/repo`" vs "the repository name" | The code stores GitHub `FullName` (`GitHubLinks.cs:27`). Use one wording |
| pipeline-contract.md:192, `GitHubLinks.cs:15` | "60 core and 10 search requests per hour or minute" | Unclear. Say "60 core requests per hour, 10 search requests per minute" if that is the intent |
| pipeline-contract.md:170 | "`result` of the v1 handlers" | `ClaudeCodeHeadless` is version 2, `GitHubLinks` is version 3 (`ClaudeCodeHeadless.cs:51`, `GitHubLinks.cs:201`) |
| `Ports.cs:27` | pipeline fields "(status, summary, steps)" | Also links and displayTitle (`Contract.cs:136-138`) |
| `Ports.cs:153` | search over "note, title or url" | Also displayTitle (`Ports.cs:255`) |
| DESIGN.md:170-172 | D58–D60 rows have four cells | The table has three columns; the last cell does not render in a column |
| Parked "Instagram reels" (242) | "A legal and technical review" unblocks them | D58 and D59 already process the caption. The row needs "caption done; transcript, comments, DMs parked" |
| Research notes | cite `PipelineRunner.cs:120-148`, `Contract.cs:201` | The lines moved (now 142-170 and 261-270). Cite symbols |
| PipelineRunner `processed` path (`PipelineRunner.cs:102-105`) | Sets only the status | A plan without `summarise` never gets `links` or `displayTitle` stored. No plan does this yet (contract:122), but a repo-as-item plan could |

---

## Graph and dynamic processors: critique and open decisions

Owner direction reviewed (not yet in DESIGN.md): the GitHub tag comes from a GitHub processor that runs when an item gets a github.com link; a repo is its own node; the graph model is settled before any build; storage is PostgreSQL, plain tables recommended. Open: Q1 repo as item or as its own node kind, Q2 trigger declaration, Q3 loop stop, Q4 list view.

Note on names: `docs/research/processing-model-architecture.md` already uses Q1–Q7 for other questions (context model, provenance, activation, cycles, concurrency, cost, tags). Rename one set before the decision goes into DESIGN.md.

### 1. The direction reverses three recorded decisions

- D48 (DESIGN.md:137): "No DAG engine and no parallel workers yet." D51 and pipeline-contract.md:95: "There is no DAG engine: the plan is a list."
- Rejected alternatives (185): "Queue per step, or Durable Functions orchestration: more moving parts".
- Rejected alternatives (180): "Extractors or a full graph slice in v1: too long before daily use." Parked (241, 244): extractors wait for "v1 in daily use"; the knowledge store is "v2".

A reversal is fine, but each needs an amendment row with the reason. The evidence base is thin: `instagram-caption.toml:1` quotes the owner "I have one item", and `display-title.toml` speaks of "the owner's two items". One processor (GitHub) and about two items do not test a general model. The small data set is also the argument of D48 for doing it now ("cheap while data is small"). Both readings are valid; the decision row must pick one.

### 2. Risks

**Loops**

- Tag loop. If the GitHub processor adds a tag, and any processor reacts to tags, the item cycles. If the owner removes the tag and the item is reprocessed, the processor adds it again. `tags` is `text[]` with no source (`SquirrelDbContext.cs:42`), so the system cannot tell an owner tag from a processor tag.
- Fan-out. A repo node that gets its own processors (README fetch, links in the README) can reach many repos. An "awesome list" README holds hundreds of github.com links. The current step caps at 3 GitHub requests per item (pipeline-contract.md:188). A graph walk has no such cap unless a depth and a budget exist.
- Identity loop. GitHub redirects renamed repositories. A key on `owner/repo` text makes a new node after a rename. `GitHubRepo` holds only `FullName` and `HtmlUrl` (`GitHubLinks.cs:27`), not the immutable numeric id.
- Version loop. A new processor version changes the config hash (`IHandler.cs:137`). If "new hash" means "ready again", one deploy reruns every item.

**Cost of Claude calls**

- The rule is "ordinary individual volume" (DESIGN.md:218). D23, the exit, is not built (F7).
- A quota stop releases the whole job, and "the next run starts at the first step" (pipeline-contract.md:125). In a loop of processors, a quota stop repeats every earlier processor unless each activation is recorded as done.
- Attempts count per job, not per processor (`JobProcessor.cs:91, 146`). One flaky processor uses the five attempts of the whole item and sets it to `failed`. Issue #102 was this class of bug for the `links` step.
- Reprocess has no guard (F8).
- One worker loop, no parallel jobs (pipeline-contract.md:85; `WorkerSetup.cs:120`). A GitHub rate-limit wait (up to 3 retries of up to 60 s, pipeline-contract.md:193) blocks the summaries of all other items. Without a token the limit is 60 core requests per hour.

**Reprocess semantics**

- `fromStep` assumes a fixed order (`PipelineRunner.cs:142-170`). A dynamic set of processors has no "from". The client contract exposes `fromStep: links` (capture-contract.md:350, 368), so removing the `links` step is a client contract change.
- The content store replaces values (pipeline-contract.md:114). There is no artifact history, so "what did this processor see" cannot be answered later. Only `capture_steps` is a history.
- The item has one `status`. `RunAsync` sets `processing` at the start of every run (`PipelineRunner.cs:36`), and the PWA live refresh watches that field. A late GitHub processor on a `summarised` item moves it back to `processing`, and a failure can end it `failed` with a good summary. The worker skips non-reprocess jobs for a final status (`JobProcessor.cs:97`), so a follow-up round needs its own rule.
- Not defined: reprocess a reel, does the repo node rerun? Delete the last reel of a repo, does the repo stay? Delete a repo, what happens to the reel's `links` and `displayTitle`?

**Migration and expand/contract**

- New tables are additive and safe.
- `links` (jsonb, `SquirrelDbContext.cs:52`) and `displayTitle` are read by the previous release and by the PWA. If the graph becomes the source, both must stay as a written projection for at least one release. D60 takes the title from "the first confirmed link", so the order of edges must be stable.
- The queue is data too. An old worker poisons a job with an unknown `kind` (`JobProcessor.cs:76-81`; pipeline-contract.md:39). Poison is final and does not mark the item. So: release N enqueues `kind: x` jobs, the owner rolls back to N-1, and N-1 destroys those jobs silently. This breaks the intent of CLAUDE.md ("an update can roll back by restarting the previous version"). Options: do not use new kinds (one pipeline job per item, the loop runs inside it); or ship "unknown kind: release with a delay" one release before the first new kind.
- The steps contraction is still open (F2). Finish it, or at least start it, before a second change on the same tables.
- Apache AGE needs `CREATE EXTENSION`. The migrations run as the role `squirrel`, which owns the schema and is not a superuser (D54, DESIGN.md:143). Only the installer has the superuser (`squirrel-install.sh:146`). AGE would need an installer step, a `squirrel-update` step for existing instances, and a restore check for the nightly `pg_dump` (D37). The installer uses PostgreSQL 18 (`squirrel-install.sh:103`). **Not confirmed**: whether Alpine has an AGE package for PostgreSQL 18; the research note also marks this "[unverified]". EF Core has no AGE support, so queries would be raw SQL. Plain tables need none of this. The same extension problem applies later to pgvector (#19).

**Pipeline contract steps and queue lanes**

- `IsEmpty` counts every lane (`PostgresProcessingQueue.cs:54-58`), and the sweep runs only when the queue is empty (pipeline-contract.md:90). A lane that no worker claims (a wrong `Worker:Lanes`, or the "gated" approval lane of research Shape C) stops the sweep for good. Follow-up jobs that keep the queue busy starve it too. Items whose enqueue failed then stay in `captured`.
- `links` is today "an optional step" in a fixed order (`Contract.cs:269`; `IHandler.cs:129-131`). `GitHubLinks.CanHandle` returns true for every item and then skips non-Instagram items inside the handler (`GitHubLinks.cs:207`; pipeline-contract.md:107). So "runs when the item has a github.com link" is already half there: the trigger is hidden in the handler body. The smallest form of the owner's decision is to move that test into a declared trigger and to lift the Instagram-only limit.
- Config hashes: a processor needs an input hash next to the config hash, or a rerun cannot tell "same input, already done" (research note, line 169).

**Azure capture-only boundary**

- D47 holds only when `CaptureItem` does not change. `CaptureItem` is also the Cosmos document (`Contract.cs:105`). D59 and D60 each changed the Cosmos adapter (`CosmosCaptureStore.cs:149, 170`) although D47 says "Stop adding pipeline behaviour to Cosmos". Every new item field or list filter repeats that cost in three adapters and the shared suite (D28).
- `ProcessingMessage` is shared with the Storage Queue adapter. A new message field must pass the shared suite on Azurite, although Azure never runs it.
- Graph ports must follow the content store and step store pattern: PostgreSQL and in-memory only (`AdapterServices.cs:16-17`).

**Single-tenant assumptions**

- No table has an owner column. Entity resolution is global. That is correct for the stated scope ("a personal tool", DESIGN.md:9), but record it, so nobody adds a tenant key "for later".
- One worker, one job at a time. Per-item locks and parallel lanes are not needed now. Building them is cost without a user.
- A repo README is untrusted input like a page (D21). If a processor's output can trigger another processor, untrusted text steers the control flow. D59 has the rule "the caption cannot add search qualifiers"; the trigger design needs the same kind of rule: triggers match on typed, validated values (a host name, a parsed `owner/repo`), never on free text from a model.

### 3. Q1: what each option breaks or simplifies

**Option (a): a repo is an item like any share**

Simplifies:
- Reuses the whole item path: plan, content store, step history, summary, tags, archive, search, the list, the live refresh, the sweep. A repo gets a summary and tags with no new code path.
- A github.com share is already an item with `sourceType` `github` (`SourceTypes.cs:6, 16`). The repo kind exists in the contract (capture-contract.md:436).
- Q4 can start as the existing list plus a relation field.

Breaks or forces:
- `id` is "Client-generated UUID" (capture-contract.md:122, 432). A worker-made item needs a server-made id, a `client` value, and a `capturedAt`. The list sorts by `capturedAt` (keyset, `SquirrelDbContext.cs:59`), so found repos mix into the owner's timeline.
- The duplicate-URL rule (#16, closed, no option chosen) becomes a hard blocker: the owner shares a repo that a reel already produced, or the reverse. `CreateIfAbsent` is keyed on id only (`Ports.cs:9`); there is no unique index on `url`.
- Every new field or filter ("origin", "hide found repos") lands on `CaptureItem`, so on Cosmos and the shared suite (D28, D47). This is the boundary cost above.
- `GET /api/tags` counts items per host for same-site suggestions (`Ports.cs:36`). Found repos add github.com items the owner never shared.
- Each found repo is a full pipeline run with a Claude summary. The owner did not ask for that content. This is the largest cost driver, and it is recursive: a repo item has text, the text has links.
- Delete: `capture_contents` and `capture_steps` cascade on the item (`SquirrelDbContext.cs:78-79, 91`). Edges need their own rule. Deleting a reel leaves a repo item the owner never shared.
- The edge still needs a table, or `links` jsonb becomes the edge store, which cannot be queried from the repo side without a scan.

**Option (b): a repo is a separate node kind in its own table**

Simplifies:
- Purely additive: new tables, new port, PostgreSQL and in-memory only. `CaptureItem`, the capture contract request side, Cosmos and the Storage Queue stay untouched. Rollback to the previous release is trivial: it ignores the tables.
- Identity is clean: one row per repo, unique key (the GitHub numeric id, with `owner/repo` as display), so entity resolution for repos is an upsert.
- No extra Claude call per repo unless a processor asks for one.
- `links` and `displayTitle` stay as a projection for clients (D59, D60), so client contract v3 keeps working.
- Delete rules are explicit: an edge row with a cascade on the item; a repo with no edges can stay or go by one rule.

Breaks or forces:
- A second read path. Q4 ("a repo with its reels") needs a new endpoint or a new response shape, and the PWA needs a second row type. The client contract grows (F5).
- A repo has no note, tags, archive state, summary or search unless they are built again for nodes. If the owner wants those on repos, (b) rebuilds what (a) gives.
- Processors on a repo node cannot reuse the item pipeline: `PipelineContext` wraps a `CaptureItem` (`IHandler.cs:41-46`), and artifacts and step history have a foreign key to `captures`.
- A directly shared repo is an item and also a node. The model needs a rule for that pair (an edge "is" from the item to the node), or the owner sees two things for one repo.
- A table per node kind does not scale to many kinds. A generic `nodes (id, kind, key, props jsonb)` plus `edges` scales, but gives weaker typing. This is a sub-decision of (b).

**Recommendation (for the owner to accept or reject): start with (b), as a generic `nodes` and `edges` pair in plain tables, with the item as an implicit node referenced by its id.**

Reasons:
1. It keeps D47 and D28 intact. Option (a) changes `CaptureItem`, and D59 and D60 show that each such change costs Cosmos and suite work.
2. It is additive and safe to roll back under the CLAUDE.md migration rules. Option (a) changes what an "item" means in a contract that clients build against.
3. It does not need the duplicate-URL decision (#16) before the first build. Option (a) cannot ship without it.
4. It adds no Claude call per found repo, so the cost stays inside the "ordinary individual volume" rule without a new budget system on day one.
5. It matches the facts today: a repo is found by a lookup (`GitHubLinks`), has a strong external key, and the UI already shows it through `links` and `displayTitle`.

When the recommendation changes: if the owner wants a found repo to have a summary, tags, archive and search like a share, (a) reuses more and (b) rebuilds it. Then choose (a), decide #16 first, add an origin field, and accept the Cosmos cost. A middle path exists: (b) for identity and edges, and "promote to item" as an explicit owner action that creates a normal share of the repo URL.

### 4. Q2, Q3, Q4: trade-offs in short

**Q2, trigger declaration.** Options are in the research note (3A static plan, 3B declared inputs and predicates, 3C subscriptions, 3D LLM planner).
- 3B is the smallest step from the code: `IHandler` already declares `Inputs` and `Outputs`, and `CanHandle(item)` is a predicate (`IHandler.cs:26-32`).
- 3C needs a job per activation, new kinds, and meets the rollback and sweep problems above.
- 3D puts untrusted text in the control flow (D21).
- Undefined in the owner's wording: "an item gets a github.com link". It can mean the item URL (`sourceType` `github`), a `github.com/<owner>/<repo>` in the text (today's rule 1), or a link that another processor found. Each gives a different trigger type.

**Q3, loop stop.** The owner named "no rerun" and "a budget per item". They are not alternatives; both are needed.
- "No rerun" needs an activation key that includes an input hash. Without the input hash, a new input (a late link) never runs; with only the config hash, a deploy reruns everything.
- A budget per item needs a unit (rounds, activations, Claude calls, third-party requests), a visible end state when it is spent, and a per-day cap across items for the Claude rule.
- The simplest safe start: one round per run, no fixpoint loop, processors react only to values from the fixed steps (`fetch`, `extract`, `summarise`), not to the output of other processors. That removes the loop by construction. A loop engine can wait for the second processor that needs one.

**Q4, the list.** The list is flat, newest first, with keyset paging on `capturedAt, id`. A grouped view ("repo with its reels") has no natural place in that order: a repo has no `capturedAt`, and a group can span pages. Options: keep the list and add a repo chip that filters (works today through `links`); a second view "Repos" from a new endpoint; nested items in the list response (breaks paging rules). The first two are additive.

### 5. Decisions still missing before a build can start

1. The graph model: node kinds, edge kinds, the key of each kind (repo: numeric id or `owner/repo`), and edge direction and order.
2. Q1, with the rule for a repo that is both shared and found.
3. The duplicate-URL rule (#16), at least "not needed yet" in writing.
4. Storage: plain tables or AGE, stated in DESIGN.md. With AGE: the extension step and the package check.
5. Which steps stay fixed. Recommended to state: `fetch`, `extract`, `summarise` stay a plan (D51); only `links` moves.
6. The fate of the `links` step, the `links` field, `displayTitle` and `fromStep: links`, with the release order (expand, then contract).
7. Trigger types and what "gets a github.com link" means (Q2). The Instagram-only limit of D59: lifted or kept.
8. The activation record: table, key (handler, version, config hash, input hash), states, attempts per activation or per job.
9. The stop rule and the budget units (Q3), and what the owner sees when a budget is spent.
10. Item status against processor state: one field or two; whether a late processor may move a `summarised` item to `processing` or `failed`.
11. Tags from processors: suggestion or auto-apply (D39 and D46 say "applies none without a tap"), tag source, and behaviour after the owner removes one.
12. Queue use: new kinds and lanes or none; the rollback rule for unknown kinds; the sweep rule when the queue is rarely empty.
13. Reprocess and delete semantics across edges (section 2). The server-side reprocess guard (F8).
14. The client contract: version rule (F5), new endpoints, the list view (Q4).
15. Backfill of existing items: by a manual reprocess, or a one-time job.
16. The Claude volume ceiling per day, and the state of D23 (F7).
17. The trust rule for triggers: typed and validated values only.
18. A tracking issue with acceptance criteria and a proof rule. #19 is too wide and #14 is closed.

Prerequisites that are not design choices: F1 (so the Azure rows do not read as options), F2 (finish the steps contraction), F4 (open trackers for the decisions).

## Not confirmed

- The state of the owner's instance (F3): read from plan files only. No connection to the host.
- An Apache AGE or pgvector package for PostgreSQL 18 on Alpine: not checked against the Alpine package index.
- The number of items on the owner's instance ("one", "two"): from plan file text, not from the database.
- Whether Microsoft login was ever set up on the instance.
- `docs/research/` was skimmed. Only `processing-model-architecture.md` sections 4-6, and the owner questions of `per-item-behaviours.md` and `duplicate-url.md`, were read in full.
- README.md was checked only by keyword search.
