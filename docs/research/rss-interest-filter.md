# RSS feeds as a timed source with an interest filter: options

> History note (D87): this document is a dated snapshot written when the base OS was Alpine. Alpine, `apk`, OpenRC and musl references below are history. The base OS is now Ubuntu 24.04 LTS (DESIGN.md D87).

Date: 2026-12-02. Issue: #13. Scope: options note only. No code or contract change. This note does not pick an option.
Labels: **[checked]** = run or read on 2026-12-02, result recorded. **[assumption]** = not verified. **[estimate]** = arithmetic from cited numbers.
Source: DESIGN.md "Ingestion ideas" (line 226): "RSS = a timed background source with an interest filter ... The filter design is open."

## 1. Summary

- The pipeline already runs one item per queue job: fetch, extract, summarise (`docs/pipeline-contract.md`, "Plan (D51)"). An RSS entry can enter as an ordinary capture, so the filter is the open part.
- Four filter options exist: A tags and notes, B Claude per entry, C embeddings, D hybrid (A then B).
- Option C is the only one that adds a new dependency: an embedding model (Claude has none) and a vector column (pgvector). It conflicts with no rule, but it pulls in the "Knowledge store" topic that DESIGN.md parks for v2.
- The timer is needed by every option. The worker has one timer today, the sweep (`JobProcessor.cs:22-23`). It has no scheduler for sources.
- "Keep or drop rejected entries" changes the schema and the contract for every option. Section 5 covers it.
- Azure stays capture-only (D47). Every option below runs on the self-hosted worker only.

## 2. Shared facts

### 2.1 What the codebase offers

| Fact | Where |
|---|---|
| A capture needs a client-made `id` (UUID). The same id twice gives 200 and no second job. | `docs/capture-contract.md:121`; `CaptureService.cs:31` |
| `CaptureService` stores then enqueues. A failed enqueue leaves status `captured`; the sweep re-queues it. | `CaptureService.cs:36-44`; `docs/pipeline-contract.md`, "Capture path" |
| `sourceType` comes from the URL host only (`github`, `arxiv`, `youtube`, `reddit`, `instagram`, `podcast`, else `web`). There is no `rss` type. | `SourceTypes.cs:6-25` |
| `client` is a required string on a capture. | `Contract.cs:34-49` (`Client`) |
| The queue message has optional `kind` (null = pipeline run) and `lane`. A worker that does not know a `kind` poisons the job. | `Contract.cs:142-149`; `JobProcessor.cs:76-79` |
| The worker polls lanes in priority order, one job at a time. | `JobProcessor.cs:32,48`; `docs/pipeline-contract.md`, "Worker rules" |
| The only timer in the worker is the sweep, every 10 minutes, and only when the queue is empty. | `JobProcessor.cs:22-23,253-264`; `WorkerSetup.cs:86-109` |
| Item statuses: `captured`, `processing`, `summarised`, `processed`, `needs-extractor`, `failed`, `blocked-auth`, `blocked-quota`. | `Contract.cs:178-188` |
| The list filters by `status`, `sourceType`, `archived` (not archived / archived / all), `tag`, `untagged`, `q`. | `Ports.cs:140-164`; `docs/capture-contract.md:217-228` |
| `q` matches note, title and URL only. It does not match the summary. | `PostgresCaptureStore.cs:55-60` |
| Every tag in use is available with counts and hosts. The summary step already sends the first 200 tags to Claude. | `Ports.cs:35-36`; `TagStatistics.cs:10-25`; `ClaudeCodeHeadless.cs:24,64` |
| A tag is at most 40 characters, at most 10 per item. A GIN index covers `tags`. | `TagRules.cs:11-12`; `SquirrelDbContext.cs:56` |
| The Claude call: `claude -p`, JSON schema output, `--tools ""`, page on stdin, 3-minute timeout, 60,000 input characters. | `ClaudeCodeHeadless.cs:18-21,101-137` |
| Prompt-injection stance: fetched text is untrusted data, no tools. | DESIGN.md D21; `ClaudeCodeHeadless.cs:101-108` |
| A usage limit gives `blocked-quota`; the worker releases the job for `Worker:QuotaDelay` (default 1 hour). | `docs/pipeline-contract.md`, "Worker rules" |
| The Cosmos/Functions target has no content store, step store or pipeline. The worker refuses Cosmos. | DESIGN.md D47; `WorkerSetup.cs:16-19` |
| No vector store, embedding code or pgvector reference exists. | grep for `vector`/`pgvector` in `src/Squirrel.Adapters/Postgres/` found no match **[checked]** |
| An item is deleted by id and takes its content and steps with it. | `Ports.cs:32-33` |

### 2.2 Checks run

1. **Feed volume [checked]**: one fetch each, 3 s apart, honest user agent. Entries in the current document: hnrss.org/frontpage 20, lobste.rs/rss 25, blog.rust-lang.org/feed.xml 10, devblogs.microsoft.com/dotnet/feed 10. A feed document holds 10 to 25 entries. How often a feed adds entries was not measured. **[assumption]**: a busy feed adds 20 to 100 entries per day, a blog feed 0 to 1.
2. **One Claude call per entry [checked]**: `claude -p` (CLI 2.1.334) with `--tools ""`, `--output-format json`, a title on stdin, the repo's flags. It took 4.7 s wall time. The JSON reported `total_cost_usd` 0.0223, 2,599 cache-creation tokens and 71 output tokens, model `claude-opus-5-5` (no `--model` given, so the CLI default). One run only. The dollar figure is the CLI's API-equivalent number; under a subscription token it is a quota use, not a charge **[assumption]**.
   **[estimate]**: 100 entries per day at about 5 s is about 8 minutes of worker time per day, if each call is that quick. Entries with a full-page fetch add the fetch time (D45: at least 2 s between requests).
3. **Embeddings [checked, docs]**: "Anthropic does not offer its own embedding model." It names Voyage AI as one provider (https://docs.claude.com/en/docs/build-with-claude/embeddings). So option C needs a second vendor or a local model.
4. **pgvector [checked, docs]**: `CREATE EXTENSION vector;` and Postgres 13+; HNSW and IVFFlat indexes (https://github.com/pgvector/pgvector, README). Whether the Alpine LXC package source has pgvector was not checked **[assumption]**.
5. **Feed parsing [checked]**: `System.ServiceModel.Syndication` is on NuGet (latest listed 11.0.0, a .NET 11 build). Whether it fits the project's .NET target and reads both RSS 2.0 and Atom 1.0 was not checked **[assumption]**. UPG-1 (.NET 11) is open (PROGRESS.md, row A1).
6. Not run: the filter quality of any option. It needs the owner's real captures and feeds.

### 2.3 Parts every option needs (not options themselves)

- **Feed list and poll state**: feed URL, last fetch time, `ETag`/`Last-Modified` for conditional requests, and the entry ids already seen. New table(s). Expand/contract applies (CLAUDE.md): new tables are safe for the previous release.
- **A timer in the worker** that polls feeds. Either a second hosted service next to `PipelineWorker` or a job of a new queue `kind`. A new `kind` is poisoned by an older worker (`JobProcessor.cs:76-79`), so a rollback needs the lane or the timer to stay off. **[reading]**
- **Entry to capture**: build a `CaptureRequest` with a new UUID, the entry link, title and `client` = a feed marker. The id must be stable per entry, or a re-poll creates a duplicate. A UUID derived from the feed id and the entry guid gives that **[assumption]**.
- **Politeness**: one fetch per feed per interval, conditional GET, back-off on 429 (the owner's rule for external calls).
- **A way to tell feed items from shared items** in the list. Today `sourceType` cannot (`SourceTypes.cs`).

## 3. Options

### Option A: match against existing tags and notes

**What it is.** For each new entry, compare title and feed summary text against the tag list and the notes of existing captures. Keep the entry when a tag name or a note keyword matches.

**What changes in the codebase.**
- Core: a pure matcher (input: entry text, tag list, note texts; output: score or yes/no). Business logic, target-neutral.
- Ports: needs the tags (`ListTagsAsync`, exists, `Ports.cs:36`). Notes: `ListAsync` pages items without text but with note (`Contract.cs:34-49`), so no new port method is needed for a first version **[reading]**. A large collection may want a "recent notes" read **[assumption]**.
- Contract: none for the filter itself.
- Migration: none for the filter.

**Cost.** No model call. CPU only. Fastest to build.

**Risks.**
- It finds only known topics. A new interest never matches (the issue says this too).
- Tag names are short and can be generic (`ai`); title substring matching gives false positives.
- Notes are free text in the owner's words; feeds use other words.
- The owner's tag set is small early on **[assumption]**, so recall is low at the start.

**What it rules out later.** Nothing. It is the cheap first stage of option D.

### Option B: ask Claude per entry, with recent captures as examples

**What it is.** One `claude -p` call per entry. Input: entry title and feed excerpt, plus N recent captures (title, summary, tags) as examples of interest. Output (JSON schema): `interested` yes/no and a short reason.

**What changes in the codebase.**
- Pipeline: a new prompt next to `SummaryPrompt` and a second use of `IClaudeCli` (`ClaudeCodeHeadless.cs:28-31`). The same flags apply (no tools, untrusted input, D21/D46).
- A handler version or config hash change if it becomes a plan step; the config table in `docs/pipeline-contract.md` ("Config hash") gets a row.
- Where it runs: either as a step in the item's plan (a new step name before `fetch`, which changes `PipelineSteps.InOrder`, `Contract.cs:200-208`, and the contract), or in the feed poller before any capture exists. The second keeps the plan unchanged but then rejected entries have no item (see section 5).
- Migration: none for the filter itself.

**Cost.**
- Per call: about 5 s and an API-equivalent 0.02 USD with the default model in the one check above (section 2.2). Smaller models via `--model` are an option **[assumption]**: not measured.
- Volume dominates: every entry costs one call. Calls share the owner's Claude quota with summaries; a limit gives `blocked-quota` and a 1-hour hold (`pipeline-contract.md`). A 100-entry burst can delay summaries of real captures unless it runs in its own lane (D50 lanes are priority-ordered, `JobProcessor.cs:48`).
- DESIGN.md D12 rule: unmodified CLI, own token, "ordinary individual volume". Hundreds of calls per day is a question for that rule. See question 4.

**Risks.**
- Quota and the D12 volume rule.
- The prompt holds untrusted feed text; the risk is the same class as D21, with no tools mitigating it.
- The examples bias the filter toward past interests (a filter bubble). **[reading]**
- Results are not deterministic; the same entry can pass today and fail tomorrow.
- A CLI or subscription change stops it (D23 names FoundryLlm as the exit for summaries; the same exit would be needed here).

**What it rules out later.** Nothing technical. It sets a per-entry cost habit that option D tries to reduce.

### Option C: embeddings against the collection

**What it is.** Embed each captured item (summary or text) and each new entry. Keep an entry when its nearest captures are close enough (cosine distance threshold).

**What changes in the codebase.**
- Ports: a new `IEmbedder` (text to vector) and a vector store port (add, nearest-neighbour). Under D47 and DESIGN.md Parked ("Knowledge store (graph + vectors) ... v2") this is the first piece of the knowledge store.
- Adapters: Postgres with pgvector (`CREATE EXTENSION vector`, a `vector(n)` column, HNSW index; README above). In-memory adapter for the shared suite (CLAUDE.md: every adapter passes the shared suite). Cosmos: none (D47, capture-only). Installer: the LXC needs the extension **[assumption]**.
- Embedding model: not Claude. Options: a hosted API (Voyage AI per Anthropic docs) or a local model **[assumption]** (not checked for this machine).
- Contract: no client change. Pipeline contract: a new artifact or table for the vector, a new step or a post-summary hook.
- Migration: expand release adds the extension and a nullable vector column or a new table; a back-fill job embeds old items. Dimension is fixed per model, so a model change means re-embedding everything (a data copy in the expand release, CLAUDE.md).

**Cost.** Per entry: one embedding call, cheap and fast **[assumption]**. One-off: embed the whole collection. Build cost is the highest of the four (new port, new adapter, extension, second vendor).

**Risks.**
- Similarity finds "more of what I saved", not "what I would like". Thin collections give poor vectors **[assumption]**.
- A new external dependency or a local model to run on the home server.
- It does not need the Claude quota.
- Threshold tuning needs real data (not checked).

**What it rules out later.** It fixes a vector dimension and an embedding model per column. It also commits the project to Postgres+pgvector among the "Knowledge store" options listed in DESIGN.md Parked (Cosmos vector search, pgvector/AGE, Neo4j), unless the vectors live in a separate table that can move.

### Option D: hybrid (cheap first pass, then Claude)

**What it is.** Option A (or C) drops the clear misses and keeps the rest for option B. The issue names "a cheap first pass, then Claude for the entries that pass".

**What changes in the codebase.** The sum of the parts used: A's matcher plus B's prompt, with a rule for the pass-through. Which first pass (A or C) is a sub-choice.

**Cost.** Claude calls only for entries that pass the first stage. How many pass is unknown **[assumption]**.

**Risks.**
- The first stage sets the recall ceiling. An entry A drops is never seen by Claude. With A as the first pass, new topics never reach Claude, so D inherits A's blind spot.
- To correct that, a share of dropped entries may need sampling to Claude **[assumption]**: extra design.
- Two stages mean two places to tune and explain.

**What it rules out later.** Nothing, if the stage interface is a single "interested?" function. Each stage can be swapped.

## 4. Comparison

| | A tags/notes | B Claude per entry | C embeddings | D hybrid |
|---|---|---|---|---|
| New model call per entry | none | 1 | 1 embedding | Claude only for the passed share |
| New dependency | none | none (CLI exists) | embedding model + pgvector | none with A first |
| New port | none | none | embedder + vector store | none with A first |
| Finds new topics | no | yes | partly (near known ones) | only if the first pass lets them through |
| Deterministic | yes | no | yes (given a model) | partly |
| Uses Claude quota | no | yes, per entry | no | yes, less |
| Pulls in v2 "Knowledge store" | no | no | yes | only with C first |
| Azure impact (D47) | none, self-hosted only | same | same | same |

## 5. Open sub-question: drop rejected entries, or keep them as "filtered"

This applies to all four options. It decides the schema and the contract.

**Drop.** Nothing is stored for a rejected entry except, probably, its feed guid in the poll state so it is not judged again **[assumption]**. No contract change. No correction is possible: the owner never sees what the filter rejected.

**Keep as filtered.** The owner can review rejected entries and correct the filter. Ways to hold them:

1. **A new item status** (for example `filtered`). `CaptureStatus` is a closed set (`Contract.cs:178-188`), listed in `docs/capture-contract.md`; adding a value is a contract change, and a PWA of the previous release shows an unknown status as it can **[assumption: not checked in `web/`]**. The default list would have to hide it: today the list shows all statuses unless `status` is set (`PostgresCaptureStore.cs:45-47`), so a new default filter is also a contract change.
2. **Use `archivedAt`.** A rejected item is stored already archived; the default list already hides archived items (`Ports.cs:141-146`, contract `archived=false` default). No contract or schema change. But it mixes "I archived this" with "the filter rejected this", and `ArchivedAt` is a user field (`Contract.cs:81-83`). Restoring is one existing PATCH (`archived:false`). **[reading]**
3. **A tag** such as `filtered` (tags are free text, `TagRules.cs`). No contract change, but the tag shows in the tag statistics and in the suggestion list given to Claude (`ClaudeCodeHeadless.cs:64`).
4. **A separate table** for rejected entries (feed id, entry guid, title, link, score, reason). An expand-only change, invisible to the previous release. The PWA would need a new view (a client contract addition) before the owner can correct anything.

"Correct the filter" needs a feedback signal. Possible signals: the owner promotes a filtered entry (a positive example), or archives/deletes a kept entry (a negative example). Options A and D (with A first) can use promotions as new notes or tags; B can add them to the example set; C adds the vector. How the signal is stored is a further design step **[assumption]**.

Cost note for "keep": a kept entry needs only a stored row, but an item in the capture table is also picked up by the pipeline unless its status stops it. A filtered item must not enter the queue, or the Claude summary quota is spent on rejects.

## 6. Questions for the owner

1. **Which filter to start with?**
   - A: free, no new dependency, finds only known topics; low recall while the tag set is small.
   - B: best at new topics; costs one Claude call per entry and runs into the D12 volume rule and the quota.
   - C: no Claude quota; needs a second vendor or a local model plus pgvector, and starts the v2 knowledge store early.
   - D: A first, then B; less quota than B, but A's blind spot sets the ceiling. Say whether the first pass is A or C.
2. **Drop or keep rejected entries?** Drop: simplest, no correction. Keep: needs one of the four holding places in section 5; each trades a contract change against a mix of meanings (archive, tag) or a new view.
3. **How is the filter corrected?** By promoting a filtered entry, by archiving a kept one, or by editing a keyword/interest list by hand. This sets what the stored data must hold.
4. **Quota and the D12 rule.** Is a daily burst of per-entry Claude calls inside "ordinary individual volume"? If not, B is limited to a small passed-through share (D) or to a small feed list. A model choice (`--model`) is also yours: the one check used the CLI default.
5. **Where do feeds come from, and how many?** A fixed list in settings, a list managed in the PWA, or an OPML import (the DESIGN.md "Importers" idea). This sets the size of the new table and any new endpoint.
6. **Poll interval and entry age.** For example every 1 hour, ignore entries older than N days on the first poll. This bounds the first-run burst for B and D.
7. **Do feed items go through the normal pipeline?** The default is yes (fetch, extract, summarise). A feed that gives full text could skip the fetch. That is a handler change and is a separate decision.
8. **Rollback rule.** A new queue `kind` is poisoned by the previous release (`JobProcessor.cs:76-79`). Accept that the timer stays off on rollback, or put the poller outside the queue so it never creates such jobs.

## 7. Contract and rule checks (for whoever builds it)

- Change `docs/capture-contract.md` and `docs/pipeline-contract.md` first (CLAUDE.md). Which file depends on the answers to questions 2 and 5.
- Keep the filter and the matcher in Core or Pipeline, with no host or target type. Feed and filter state need a store port with an adapter test in the shared suite (CLAUDE.md).
- Azure host: no change. Feed polling, filtering and any vector store are self-hosted only (D47).
- Migrations: only additive in the first release (new tables, nullable columns). Any removal waits for a later release (CLAUDE.md, "Database migrations").
- Identity: the poller acts for the owner. Items need an owner or the same single-user model as today **[assumption: not checked how items map to users]**.

PR proof: not applicable. This change is documentation only. No user-facing or runtime behavior changes.
