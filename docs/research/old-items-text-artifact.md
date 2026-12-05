# Old items lack the `text` artifact: options

Date: 2026-12-02. Issue: #24. Scope: options note only. No code or contract change. The owner decides; this note picks no option.
Labels: **[assumption]** = not checked against code or a primary source. File references are to this repo at `f9781e4`.

## 1. Facts

- A reprocess message can carry `fromStep` (`fetch`, `extract`, `summarise`): `CaptureService.cs:73-80`, `CaptureEndpoints.cs:103-116`.
- `ResumeIndexAsync` (`PipelineRunner.cs:120-148`) collects every input of the steps from `fromStep` on, minus what those steps write themselves. If one input is missing from the content store, it logs and returns 0. The run then starts at `fetch`.
- The summary handler reads `text` and `title` (`ClaudeCodeHeadless.cs:57`). So a resume from `summarise` needs both artifacts, not only `text`.
- Before D51 the extracted text lived under the name `extract/Readability/1` (`docs/pipeline-contract.md:129`). The same name is in test fixtures (`ContentStoreContract.cs:25-32`). The git history is squashed (`41bb617` holds D51), so the pre-D51 code cannot be read. Treat the old name as documented, not re-verified **[assumption]**.
- Old items have no `title` and no `page.html` / `page.json` artifact. D51 says the fetched HTML was memory-only before (DESIGN.md D51). The old extract result did carry a `title` field: fixture `CaptureStoreContract.cs:437`. The StepHistory migration copied old step results into `capture_steps` (`20261129145621_StepHistory.cs:46-55`). So the title is probably recoverable from `capture_steps.result` **[assumption: not checked on real data]**.
- The first full run of an old item after D51 stores `page.html`, `page.json`, `text` and `title` (`PipelineRunner.cs:81-87`). So the cost in the ticket is paid once per item. Later reprocesses resume without a fetch.
- Test `From_step_summarise_without_stored_text_runs_every_step` (`PipelineRunnerTests.cs:438`) covers the fallback. I ran `dotnet test tests/Squirrel.Core.Tests --filter PipelineRunnerTests` on 2026-12-02: 25 passed, 0 failed.
- Azure is capture-only (D47). It has no content store and no step store (`pipeline-contract.md:15-17`). Every option below touches the Postgres target only.

## 2. Checks I could not run

- I have no access to the owner's database. I did not count affected items. Query to run on the Postgres target:

```sql
SELECT count(*) FROM captures c
WHERE c.status = 'summarised'
  AND NOT EXISTS (SELECT 1 FROM capture_contents k WHERE k.item_id = c.id AND k.name = 'text');
```

- Second query, to see whether the old name exists and the old title is in the step history:

```sql
SELECT count(*) FROM capture_contents WHERE name = 'extract/Readability/1';
SELECT count(*) FROM capture_steps WHERE step = 'extract' AND result->>'title' IS NOT NULL;
```

- Not checked: whether old text equals what the current `CleanText` would give (`ReadabilityExtract.cs:178`). Not checked: how many old items have live pages.

## 3. Options

### A. Accept

- **What:** Change nothing. The first reprocess of an old item runs `fetch`, `extract` and `summarise`. It stores all four artifacts. Later reprocesses resume.
- **Changes in code:** None. Optionally keep the sentence in `pipeline-contract.md:129`.
- **Cost:** Zero build cost. One extra fetch per old item that the owner reprocesses. The fetch is paced at 2 s between requests (D45).
- **Risks:** The page may be gone, changed or blocked by then. The new text and summary can differ from the old ones. A dead page ends in `failed` or `needs-extractor`, and the item loses a good summary state. I did not trace whether the old summary stays in `summary` in that case **[assumption]**.
- **Rules out later:** Nothing. Option B, C or D stays possible.

### B. One-time SQL copy in an expand migration

- **What:** An EF migration copies `extract/Readability/1` to `text`, and the old step result title to `title`, for items that lack them. Precedent: the StepHistory migration copies data in the expand release (`20261129145621_StepHistory.cs:46-55`).
- **Changes in code:** One Postgres migration. No port, contract or runner change. No Azure change (D47). The old rows stay (expand/contract, CLAUDE.md), so a rollback reads the old name.
- **Cost:** Small: one SQL statement, plus an adapter test with seeded old rows. No fetch and no Claude call. Runs at update time.
- **Risks:** Rows with the old name may be missing for items whose extract stopped as thin content **[assumption]**. Those items stay without `text`, which is correct. Title may be empty for some items. The copy is per row, so a big table makes the migration long **[assumption: table size unknown]**. Text from the old extractor version may differ from the current one. This is the same input the old summary used.
- **Rules out later:** Nothing for the text. `page.html` stays absent, so `fromStep: extract` still fetches for old items. A later change of the extractor version cannot reuse the old HTML.

### C. Read-time fallback in the runner

- **What:** `ResumeIndexAsync` (or the content store) reads the legacy name when `text` is absent. The runner then saves it as `text`.
- **Changes in code:** `PipelineRunner.cs`, and a decision where the legacy name lives. Business logic would know a storage detail. That goes against the target-neutral rule (CLAUDE.md). A hidden alias inside `PostgresContentStore` keeps core clean but breaks the "one name, one text" port definition (`Ports.cs:39-50`), and the shared adapter suite must then define it.
- **Cost:** Small to medium. Code stays forever, or until a later release removes it.
- **Risks:** Hidden behavior. Two adapters must then agree on the alias. Title still needs a source.
- **Rules out later:** Makes the legacy name a permanent part of the contract until removed.

### D. One-time backfill job (re-fetch and extract)

- **What:** A queued job per old item runs `fetch` and `extract` and stores all artifacts, including `page.html`. Delivery options: a new queue `kind` (for example `backfill`), or a plain `reprocess` message with `fromStep` `fetch` queued for every old item from a script.
- **Changes in code:** A new `kind` needs a contract change first (`pipeline-contract.md:39`) and a handler in `JobProcessor`. Today the worker poisons every unknown kind (`JobProcessor.cs:76-81`). So a rollback to the previous release poisons backfill jobs left in the queue, which breaks the rule that a release must keep working with the next one's data (CLAUDE.md). The plain `reprocess` variant needs no code, but it runs `summarise` too.
- **Cost:** One fetch per old item, paced at 2 s (D45), plus one Claude call per item if `summarise` runs (usage limit risk, `blocked-quota` in `pipeline-contract.md:112`). Run time is item count × about 2 s at minimum.
- **Risks:** Same as option A, but at scale and without the owner's choice per item. Pages that changed or died turn good items into `failed` or `needs-extractor`. Mass fetching from one address raises the 429 and block risk (D45 handles one retry on 429). A summary rerun replaces the old summary.
- **Rules out later:** Nothing. It gives the best base for later extractor changes, because `page.html` is stored.

### Combinations

B then A: copy text and title, accept a fetch for `extract`. D only for items that B could not fix. These are variants, not recommendations.

## 4. Questions for the owner

1. **How many old items exist, and do they matter?** Run the queries in section 2.
   - Few or not important: A costs nothing.
   - Many, and you reprocess them in bulk: B or D saves fetches.
2. **Do you want old items to resume from `summarise` without any fetch?**
   - Yes: B (SQL copy) or C (read fallback). B keeps core clean; C keeps the old rows untouched but adds a permanent alias.
   - No: A or D.
3. **Do you want `page.html` for old items (so an extractor change needs no fetch)?**
   - Yes: only D gives it. It costs fetches and can degrade items whose pages changed.
   - No: A, B or C are enough.
4. **If a re-fetch fails for an old item, what should happen to its current summary?**
   - Keep it and record the failed step: needs a runner change; not part of any option above.
   - Accept the item going to `failed` or `needs-extractor`: matches today's behavior.
5. **If D: new `kind` or plain `reprocess` messages?**
   - New `kind`: clean, but needs a contract change and a rollback plan for poisoned jobs.
   - Plain `reprocess` from `fetch`: no code, but it also reruns `summarise` and uses the Claude quota.
