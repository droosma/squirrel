# A second share of the same URL: options

Issue: https://github.com/droosma/squirrel/issues/16. Status: options note. It picks no option. The owner decides.
Date: 2026-12-02. Scope: docs only. No code changed.

Labels: **[repo]** = checked in this repo (file:line). **[karakeep]** = read in the Karakeep source or docs. **[assumption]** = not verified.

## 1. What happens today

- A client sends a UUID `id`. The id is the item id, so a retry cannot create a duplicate. `docs/capture-contract.md:121`, `:150`. [repo]
- `CaptureService.CaptureAsync` calls `store.CreateIfAbsentAsync(item)`. If the id exists, it returns `Existing` and changes nothing. `src/Squirrel.Core/CaptureService.cs:28-32`. [repo]
- The contract states the same for a retry: "the server changes nothing. It ignores the `tags` and `note` of the retry." `docs/capture-contract.md:158` (the "(v2) On 200" paragraph). [repo]
- The port compares ids only. `src/Squirrel.Core/Ports.cs:8-9`. [repo]
  - Postgres: `ON CONFLICT (id) DO NOTHING`. `src/Squirrel.Adapters/Postgres/PostgresCaptureStore.cs:12-30`. [repo]
  - Cosmos: partition key is `/id`, create, then catch 409. `src/Squirrel.Adapters/CosmosCaptureStore.cs:8`, `:24-35`. [repo]
- Nothing looks at the URL on write. Postgres has no index on `url`. The indexes are `(captured_at,id)`, `(status,…)`, `(source_type,…)` and a GIN on `tags`. `src/Squirrel.Adapters/Postgres/SquirrelDbContext.cs:52-56`. [repo]
- So a second share of one URL, with a new client id, creates a second item and queues a second pipeline run. [repo, from the code above]
- The server stores the URL as `Uri.AbsoluteUri`. `docs/capture-contract.md:143`, `src/Squirrel.Core/UrlResolver.cs:35-40`. It does not remove fragments, tracking parameters, `www.` or a trailing slash. [repo; the "does not remove" part is read from the contract, not tested]
- A delete is hard. A later POST with the same id creates the item again. `docs/capture-contract.md:326`. [repo]
- The pipeline skips a `captured` or `sweep` job when the item has a final status. It always runs a `reprocess` job. `src/Squirrel.Core/Pipeline/JobProcessor.cs:97`, `docs/pipeline-contract.md:74`. [repo]
- Both clients treat 200 and 201 as "saved". `web/lib/sync.js:46`, `extension/lib/capture.js:108`. [repo] A new 200 meaning needs no client change. A new body field needs a contract change first.
- DESIGN.md lists "duplicate-URL modes" as not discussed. `DESIGN.md:229`. [repo]

## 2. What Karakeep does

Karakeep has no duplicate-mode setting that I found. It has one fixed rule. The issue text lists "skip, overwrite, append". I could not find those as settings. [karakeep, with limits below]

- A link bookmark with an exact URL match for the same user is a duplicate. The match is on the raw input URL. `packages/trpc/routers/bookmarks.ts`, function `attemptToDedupLink`. The source comment says it "doesn't 100% protect from duplicates because of races." [karakeep]
- On a duplicate, it returns the existing bookmark with `alreadyExists: true`. It creates no row. It starts no crawl, no summary and no tagging job. [karakeep]
- Unless the source is `rss` or `import`, it also re-saves: it unarchives the bookmark, sets `createdAt` to now, and overwrites title, note, summary and favourite only if the caller sent them. It does not touch tags. [karakeep]
- The REST docs say only: "if the URL already exists, the existing bookmark is returned with a 200 status." https://docs.karakeep.com/api/create-bookmark (v0.35.0). [karakeep]
- Not verified: line numbers, the REST route code, the extension and mobile behavior, `packages/shared/config.ts`. [assumption: no hidden setting]

Read as options for Squirrel, Karakeep's fixed rule is "skip, plus a partial overwrite of the user fields, with no new fetch".

## 3. The cheap checks

| Check | Result |
|---|---|
| Is there any URL lookup or unique index in the stores? | No. See section 1. [repo] |
| Do existing production data hold duplicate URLs? | Not run. This worktree has no database. Before any unique index, run `SELECT url, count(*) FROM captures GROUP BY url HAVING count(*) > 1;` on the live database. |
| Do clients break on a changed 200 body? | Not run. Both clients read only the status code in the lines cited above. The body is unchecked. [assumption] |
| Karakeep behavior | Read from source and docs. See section 2. |

## 4. A decision before the options: when are two URLs "the same"?

Every option needs a match rule. The owner must pick it. Candidates:

- **Exact `Uri.AbsoluteUri`.** It is the value already stored. It is cheap. It misses `#fragment`, `utm_*`, `www.`, `http` vs `https`, trailing slash.
- **A key built by a new normalization.** It catches more. It needs a written rule in the contract. A wrong rule merges two different pages. It needs a stored `urlKey` column (a migration) or a computed index.
- **The page's canonical URL.** `PageMetadata` already reads `canonicalUrl` (`DESIGN.md:222`). [repo] It is known only after the fetch step. A duplicate would exist for a while, and be found later. [assumption: the pipeline can merge after the fact]

## 5. Options

Two axes: what happens to the existing item (A to D), and whether the pipeline fetches again (a switch on A to D).

### A. Skip: return the existing item

The server finds the item with this URL. It returns 200 with the existing id and status. It changes nothing.

- Changes:
  - Contract: a new rule next to the id rule (`docs/capture-contract.md:150`). The body may stay `{id, status}`. The id now may differ from the one sent. A client that stores its own id for the share (the PWA saves to IndexedDB under the client id, D11) must handle the returned id. [assumption: the PWA only checks the status]
  - Port: a new `ICaptureStore` operation, or a changed `CreateIfAbsentAsync`, that looks up by URL. The shared adapter suite must define it (CLAUDE.md).
  - Postgres: an index on `url`. A unique index gives an atomic rule. It fails to build if duplicates exist. Expand step: create a non-unique index first, clean up, then add uniqueness in a later release. [assumption: this order; follows CLAUDE.md expand/contract]
  - Cosmos: the partition key is `/id`. A URL lookup is a cross-partition query. A unique-key policy is fixed at container creation, so it cannot be added to the live container. [assumption: from Cosmos docs, not re-read today] Dedup is not atomic there. Two parallel shares can both pass. D47 says Azure is capture-only, and capture is where this rule runs. So the Azure adapter cannot be skipped.
- Cost: small. One lookup per share.
- Risks:
  - The note and tags from the second share are lost. A user who adds a note on the second share sees "saved" and loses the note. This is the main risk.
  - A deleted-then-reshared URL: fine, no row exists.
  - Races: two shares within milliseconds. Needs a unique index on Postgres. Not possible on Cosmos without a different design.
- Rules out later: nothing hard. Merge (D) can replace it later. The 200 meaning "the id you sent is not the id" stays in the contract.

### B. Overwrite: replace the existing item with the new share

The new share replaces the user fields (note, tags, `capturedAt`, maybe title) of the existing item. Karakeep does a partial form of this. [karakeep]

- Changes:
  - Contract: define which fields the second share overwrites and which stay (`archivedAt`, `status`, `summary`, steps). Today POST ignores the body of a known id. `docs/capture-contract.md:158`. This changes it.
  - Port: an atomic read-modify-write by URL. `UpdateAsync(id, change)` exists (`Ports.cs:21`) and is atomic by id. A URL variant is new.
  - Decide: does the old note survive when the new share has no note? (Karakeep: yes, only supplied fields change. [karakeep])
  - Migration: same index question as A.
- Cost: medium. The field-by-field rules need tests on every adapter.
- Risks:
  - Data loss. The old note or tags are gone, with no undo. The contract has no history for user fields.
  - An old offline share that arrives late can overwrite a newer edit. `capturedAt` could order them. [assumption: needs a rule, "newer capturedAt wins"]
  - A bumped `capturedAt` changes list order (the list is newest `capturedAt` first, `src/Squirrel.Core/Ports.cs:12`). [repo]
- Rules out later: the old values are lost. Append or merge with history cannot restore them.

### C. Append: keep both items

The server creates a second item. This is today's behavior, made explicit. The URL is not unique.

- Changes:
  - Contract: state it. "Two items can have the same URL." No code change.
  - Optional: a "same URL" link between items (a read-time query, or a stored `duplicateOf`). Not required.
- Cost: zero for the rule. Storage and pipeline cost per duplicate: one fetch, one extraction, one summary through the Claude CLI (D23 limits use to ordinary individual volume).
- Risks:
  - The list shows the same page twice. The tag statistics count both (`TagStatistics.Summarize`, `src/Squirrel.Core/TagStatistics.cs:10`). [repo]
  - Each duplicate triggers a fetch of the same site. A repeated share of a rate-limited site (Reddit, Instagram, D41) repeats the problem.
  - Search returns two hits.
- Rules out later: a unique index on `url` needs a clean-up migration first. Merging later is a data job, not a rule.
- Keeps open: a user who wants a second note on the same page (a different reason for saving). Nothing else keeps this.

### D. Merge: skip the new item, combine the user fields

The server keeps the existing item. It adds the new note and tags to it.

- Changes:
  - Contract: the merge rules:
    - Tags: union, then the existing normalization and the limit of 10 (`docs/capture-contract.md:199-203`). Which tags are dropped when over 10?
    - Note: append with a separator, or keep the old one, or keep the longer one. The 2000 limit applies. What if the join exceeds 2000?
    - Archived: unarchive or not (Karakeep unarchives [karakeep]).
  - Port: the same atomic URL-keyed read-modify-write as B. Reuses the existing tag normalization.
  - Migration: same index question as A.
- Cost: medium to high. The rules need examples and tests on every adapter.
- Risks:
  - The note grows by accident on every re-share.
  - The merge is not idempotent unless the rule says so: a retry of the second share (same client id, now a different id than the stored one) would append twice. The rule needs the sent `id` stored or the merge needs a no-op on equal text. [assumption: this is a real problem; not tested]
  - The user sees a merge they did not ask for.
- Rules out later: the original note text is changed in place. A history of notes needs a new field.

### The fetch switch (applies to A, B, D)

After a duplicate, the server can:

1. **Not fetch again.** The old summary and text stay. Karakeep does this. [karakeep] Cost: zero. Risk: a stale page.
2. **Enqueue a `reprocess` job** (`ProcessingReason.Reprocess`, `src/Squirrel.Core/CaptureService.cs:80`, used today by the reprocess endpoint). [repo] No new queue type. The pipeline already runs it even for a final status (`JobProcessor.cs:97`). Risks: a pipeline run that replaces the summary and steps of an item the user may have read. Repeated shares make repeated runs. It works on self-hosted only (D47: Cosmos has no pipeline), so on Azure this switch has no effect. [repo]
3. **Fetch only when the stored result is old or failed.** Needs an age rule and a status rule. More state, and more to test.

The fetch switch does not need a contract change if the answer is 1. Answer 2 or 3 needs a rule in `docs/pipeline-contract.md`.

## 6. Summary of trade-offs

| | A skip | B overwrite | C append | D merge |
|---|---|---|---|---|
| New note or tags from the second share | Lost | Replace the old ones | Kept (separate item) | Combined |
| Old note or tags | Kept | Lost | Kept | Kept (maybe changed) |
| New port operation | URL lookup | URL read-modify-write | None | URL read-modify-write |
| Index on `url` | Yes | Yes | No | Yes |
| Cosmos can do it atomically | No | No | n/a | No |
| Contract text | Small | Large | One sentence | Large |
| Same page twice in the list | No | No | Yes | No |
| Hard to undo later | No | Yes | No (merge job later) | Partly |

## 7. Questions for the owner

1. **What is "the same URL"?**
   - Exact stored URL: simple, misses tracking parameters and fragments.
   - A normalized key (strip fragment, `utm_*`, `www.`, trailing slash): catches more, needs a written rule and a new column.
   - Canonical URL after the fetch: most exact, found late, needs a later merge step.
2. **What should a second share do to the existing item?**
   - A (skip): safest, loses the new note.
   - B (overwrite): the newest share wins, loses the old note.
   - C (append): no rule, two items, more fetches.
   - D (merge): loses nothing, needs the most rules.
3. **Should a second share fetch the page again?**
   - No (Karakeep's choice).
   - Yes, always, through `reprocess`.
   - Only when the stored result is old or failed.
4. **Should the second share unarchive the item and move it to the top of the list?** Karakeep does both for non-automated sources. [karakeep] Moving it changes `capturedAt` order. Not moving it keeps the list stable.
5. **Does the rule apply on Azure?** D47 makes Azure capture-only, and the rule runs at capture.
   - Same rule, with a non-atomic lookup on Cosmos (a rare race creates a duplicate).
   - A weaker rule on Azure (for example C there).
   - The shared adapter suite then needs to say which.
6. **Is there a different rule for automated sources** (importers, RSS from `DESIGN.md:220-228`)? Karakeep exempts `rss` and `import` from the re-save. [karakeep] The `client` field already names the source. `docs/capture-contract.md:127`.
7. **Does existing data hold duplicates?** Run the query in section 3. If it does, a unique index needs a clean-up release first (expand/contract).

## 8. Sources

- Repo files cited above, at commit `f9781e4`.
- Karakeep `packages/trpc/routers/bookmarks.ts`: https://raw.githubusercontent.com/karakeep-app/karakeep/main/packages/trpc/routers/bookmarks.ts
- Karakeep API docs: https://docs.karakeep.com/api/create-bookmark
