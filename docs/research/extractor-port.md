# Extractor port and the first source-specific extractors (GitHub, arXiv, Reddit)

Date: 2026-12-02. Issue: #42. Scope: options note only. No code or contract change. The owner decides; this note picks no option.
Labels: **[assumption]** = not checked against code or a primary source. File references are to this repo at `07f728b`.
Related: #10 (structured metadata, closed, built), #14 (per-item behaviours, [per-item-behaviours.md](per-item-behaviours.md)), #11 (YouTube), #21 (podcasts), #15 ([rendered-page-capture.md](rendered-page-capture.md)).

## 1. Facts

### 1.1 What exists in the code

- **A port for extraction already exists in practice.** `IHandler` has `Step`, `CanHandle(CaptureItem)`, `Inputs`, `Outputs` and `RunAsync` (`src/Squirrel.Core/Pipeline/IHandler.cs:11-35`). `HandlerRegistry.Plan` picks, per step, the first registered handler whose `CanHandle` is true (`IHandler.cs:120-128`). The registry comment says: register specific handlers before generic ones (`IHandler.cs:118`).
- The two generic handlers accept nearly every item: `GenericHttpFetch.CanHandle` accepts any http or https URL (`GenericHttpFetch.cs:73-74`). `ReadabilityExtract.CanHandle` returns `true` (`ReadabilityExtract.cs:137`).
- Handlers register in `WorkerSetup.AddSquirrelWorker`, in this order: fetch, Readability, Claude (`WorkerSetup.cs:35-38`). Each source-specific handler needs one more line there.
- `CaptureItem.SourceType` comes from the URL host: `github`, `arxiv`, `youtube`, `reddit`, `instagram`, `podcast`, `web` (`SourceTypes.cs:6-21`, `FromUrl` at `:24-42`). `sourceType` is part of the client contract (`docs/capture-contract.md:435`) and the list API filters on it (`Ports.cs:152`, `:251`).
- The plan has three fixed steps: `fetch`, `extract`, `summarise` (`Contract.cs:201-208`). A step with no handler stops the run with `needs-extractor` (`PipelineRunner.cs:48-52`). A handler that returns `StepOutcome.Stop(NeedsExtractor, ...)` also ends the item as `needs-extractor` (`PipelineRunner.cs:76-79`; thin content at `ReadabilityExtract.cs:165-168`; blocked fetch at `GenericHttpFetch.cs:109-124`).
- A reprocess job re-runs an item with a final status (`pipeline-contract.md:74`). `fromStep` can start at `extract` or `summarise` when the artifacts are stored (`pipeline-contract.md:100`). So a new extractor needs no new reprocess mechanism.
- The config hash of a handler covers name, version and `Configuration` (`IHandler.cs:128-135`). A new extractor version gets a new hash in the step history.
- `Readability` already reads structured metadata (issue #10): `type`, `author`, `publishedTime`, `video`, `language`, `keywords` (`docs/pipeline-contract.md:157-160`). `PageMetadata.Read` is at `ReadabilityExtract.cs:25`.
- Outbound HTTP has one guarded client in the worker, with SSRF rules and an honest user agent `Squirrel/<version> (+personal archiver)` (`GenericHttpFetch.cs:42`, `:195`; D41, D45). A new extractor that calls an API needs the same guard **[assumption: the fetch rules do not transfer as they are; the host and path differ]**.
- Azure is capture-only (D47). The worker refuses Cosmos (`WorkerSetup.cs:16-19`). So every option below runs on the self-hosted target only.

### 1.2 Probes (2026-12-02, from this machine, honest user agent, 3 s between requests)

PROGRESS.md records the 2026-11-29 probe: GitHub, arXiv and BBC summarise with the generic path; Reddit returns an 8 KB shell titled "Reddit" with no OpenGraph (`PROGRESS.md:24`, `:151`). I re-ran cheap checks:

| Request | Result |
|---|---|
| `GET https://www.reddit.com/r/dotnet/comments/1abc/test/` (page URL; the path is a made-up id) | 200, 8 425 bytes, `text/html`, `<title>Reddit</title>`. Same shell as 2026-11-29. A made-up id gives the same answer as a real post, so the shell does not depend on the post. |
| `GET https://www.reddit.com/r/programming/top/.json?limit=1` | **403**, HTML block page (~190 KB). The public JSON endpoint is blocked for this client. |
| `GET https://old.reddit.com/r/programming/` | 302 (target not followed; not checked). |
| `GET https://www.reddit.com/r/programming/.rss` | 404, an Atom "Not Found" feed. |
| `GET https://api.github.com/repos/dotnet/runtime/readme` | 200, JSON with `download_url`/`content` metadata (README body not fetched). |
| `GET https://export.arxiv.org/api/query?id_list=1706.03762` | **403** (134 bytes). **[assumption: the block comes from the user agent or the IP; not investigated.]** |

Not run: the arXiv `abs` page, the GitHub repo page and an authenticated Reddit OAuth call. The first two are reported as summarising fine on 2026-11-29 (PROGRESS.md). OAuth needs an app registration and credentials that this task does not have.

### 1.3 Count of `needs-extractor` items by host: **not available**

The count in the acceptance criterion needs the production database. This worktree has no database and no running Postgres (`docker ps` is empty; no connection settings in the environment). I cannot give a number, and I do not guess one.

The owner can get it with this query **[assumption: column names follow the EF defaults of the `captures` table (`20261129144543_QueueLanes.Designer.cs`); check before running]**:

```sql
SELECT "SourceType", count(*) AS items
FROM captures
WHERE "Status" = 'needs-extractor'
GROUP BY "SourceType"
ORDER BY items DESC;
```

`sourceType` groups by a fixed host list, so "web" hides the long tail. For the host of the `web` rows, group on the host of `"Url"`:

```sql
SELECT split_part(split_part("Url", '://', 2), '/', 1) AS host, count(*) AS items
FROM captures
WHERE "Status" = 'needs-extractor' AND "SourceType" = 'web'
GROUP BY host ORDER BY items DESC LIMIT 20;
```

The API route works too: `GET /api/captures?status=needs-extractor&sourceType=reddit` per type, and count the pages (`capture-contract.md:217`).

What the code does tell us about the likely groups (no counts):
- Instagram (parked for a legal review, see DESIGN.md Parked), YouTube (#11) and podcasts (#21) end `needs-extractor` and have their own tickets.
- Reddit ends `needs-extractor` by thin content (1.2).
- GitHub and arXiv do not end there (PROGRESS.md). Their extractors would improve the text, not rescue items. **[assumption: the owner has seen items on these hosts end `needs-extractor`, because the ticket names them; the data is not in this repo.]**
- A `web` item can end `needs-extractor` for any site that needs JavaScript or blocks the worker. No source-specific extractor fixes those. Option C (rendered page) targets that group.

## 2. What "Extractor port" can mean

The ticket asks for "the port itself" and three extractors. Two readings exist. The choice in 3.1 comes first.

## 3. Options

### 3.1 Shape of the port

**Option P1: no new port. A source-specific extractor is an `IHandler`.**
- What it is: a handler with `Step` `fetch` (or `extract`) and `CanHandle` on `item.SourceType`. It registers before the generic handler in `WorkerSetup.cs:35-38`.
- Changes: one class and one registration line per extractor. No change to `IHandler`, the contract, the queue or the database. Tests follow the existing handler tests (for example `tests/Squirrel.Worker.Tests/GenericHttpFetchTests.cs`).
- A source-specific fetch writes `page.html` and `page.json` as today, and Readability reads them. Or it writes `text` and `title` itself and skips Readability. The second case needs a way to skip the extract step: today `Readability.CanHandle` is always true and the plan has one handler per step, so the specific handler must cover `extract` too, as a second class. **[assumption: the plan allows a source-specific `extract` handler placed before Readability, because `Plan` takes the first match per step; no test checked this.]**
- Cost: the lowest. Days, not weeks, per extractor **[assumption: effort estimate]**.
- Risks: the generic step names do not fit a source that needs one API call and no HTML. The fetch artifact names (`page.html`) then mislead. A handler that returns text from JSON must store it as `page.html` or skip the fetch step.
- Rules out later: nothing. P2 can be added by refactoring the handlers.

**Option P2: a dedicated `IExtractor` port that replaces fetch and extract for a source.**
- What it is: `IExtractor { bool CanExtract(item); Task<Extracted> ExtractAsync(item, ct) }`, where `Extracted` holds text, title and optional structured metadata. One adapter class (`GitHubExtractor`, `ArxivExtractor`, `RedditExtractor`) per source. A single plan entry (an `ExtractorStep` handler) calls the first extractor that matches. If none matches, the generic fetch and Readability run.
- Changes: a new interface in `Squirrel.Core` (target-neutral), a registry, one wrapper handler, and the plan. The wrapper must declare `Outputs` `text` and `title` and no `page.html`. Then `fromStep` `extract` rules (`pipeline-contract.md:100`) need a rule for items whose fetch step has no `page.html`. That is a **pipeline-contract change first** (CLAUDE.md: contract first).
- Cost: medium. A contract section, a registry, a wrapper handler, tests for the plan and resume rules.
- Risks: two ways to do the same thing (handler and extractor). The existing `IHandler.CanHandle` already gives the same dispatch (1.1). The gain is a narrower interface for source authors.
- Rules out later: a source that needs several steps (YouTube: download, transcribe) does not fit one `ExtractAsync`. #11 and #21 would stay as handlers. That leaves two extension styles for good.

**Option P3: add steps to the plan for sources that need more than one.**
- What it is: let the plan hold more than `fetch`, `extract`, `summarise` (D48 says YouTube and podcast "do not fit the fixed shape"). Extractors become ordered steps per `sourceType`.
- Changes: `PipelineSteps.InOrder` and the contract change; the sweep, resume and step-history rules too. Overlaps with the per-item-behaviours work (#14).
- Cost: high. Out of scope for GitHub, arXiv and Reddit alone.
- Rules out later: nothing, but it commits the plan model before #11 and #14 pick theirs.

### 3.2 First extractor

Counts decide this under the ticket's own rule ("pick by the biggest group of parked items"), and the counts are missing (1.3). The facts that do not need counts:

**Option R: Reddit first.**
- The only one of the three that fails today (1.2).
- The public `.json` and `.rss` routes fail from this client (1.2). **[assumption: the block is not a rate limit; one request each was tried.]** The documented way is the OAuth API with an app registration and credentials. Reddit publishes its API terms and rules; their current terms on personal use, rate limits and data use were **not checked** here. The owner must read the Data API terms before building **[assumption: the terms restrict some uses; unverified]**.
- Changes: a credential in configuration (CLAUDE.md: no secrets in files; environment or local git-ignored settings only), a token cache, and a rate limit. A second outbound HTTP path with its own SSRF and user-agent rules.
- Cost: medium to high.
- Risks: Reddit can change terms or block the client again. An extractor that breaks leaves items in `needs-extractor`, as today, so the failure is safe.
- Rules out later: nothing. It adds the first credential-bearing extractor, which sets the pattern for the rest.

**Option G: GitHub first.**
- The generic path already summarises GitHub pages (PROGRESS.md). The gain is better text: the README as Markdown instead of a rendered page, plus repo metadata (description, language, stars, topics, license) via the REST API. The API answers for a public repo without a token (1.2). Unauthenticated limits exist **[assumption: 60 requests per hour per IP; not checked against the current docs]**.
- Changes: one handler. Output fits `text`, `title` and the `result` fields. Structured fields (topics, language) need a place: today `Readability` has `keywords` and `type` in its step result; a GitHub handler could reuse those names.
- Cost: low.
- Risks: it fixes no failing item. Value is quality, not coverage.
- Rules out later: nothing.

**Option A: arXiv first.**
- The generic path summarises arXiv `abs` pages (PROGRESS.md). The gain is the abstract plus authors and categories, or the PDF text. arXiv publishes an API and a bulk-access policy; the API call returned 403 from this client (1.2), so the route is not verified.
- Changes: one handler. PDF text needs a PDF-to-text step and a new content type in fetch (fetch accepts HTML only, `GenericHttpFetch.cs:119`). That is a contract change.
- Cost: low for the abstract, medium for the PDF.
- Risks: the 403 above. The cause is unknown.
- Rules out later: nothing.

**Option N: none of the three first.** Build the rendered-page route (#15) or the YouTube handler (#11) first, if the counts show those groups are bigger. This is the likely outcome if `web` and `youtube` dominate the query in 1.3 **[assumption: no data]**.

### 3.3 Relation to #10 and #14

- #10 is built. A source-specific extractor can write structured fields into its step `result` with the same names as `Readability` (`pipeline-contract.md:157-160`). Using other names splits the shape of `result`.
- #14: per-item behaviours attach to the flow, not to the extractor. P1 and P2 do not conflict with any of its options. P3 does overlap and should wait for that decision **[assumption: the owner has not yet picked a #14 option]**.

## 4. Test plan, per option (when chosen)

Fixed for every extractor, per the adapter rule in CLAUDE.md and the existing handler tests:
- A unit test with a recorded response (no live network in the test suite).
- A plan test: the extractor is picked for its `sourceType`, and the generic handlers still run for `web`.
- A resume test for P2 and P3 (`fromStep` with no `page.html`).
- A failure test: the API blocks or limits, the handler returns `needs-extractor`, not `failed`.

## 5. Questions for the owner

1. **Counts first?** Run the queries in 1.3 on the production database and paste the result. Without it the ticket's own rule ("biggest group") cannot pick. Option: (a) run now; (b) pick by value without counts, which breaks the ticket's rule.
2. **Port shape.** P1 (handlers only, no new interface, cheapest) or P2 (a narrow `IExtractor`, a contract change, two extension styles) or P3 (more plan steps, wait for #14)? Trade-off: cost now against a cleaner story for authors later.
3. **First extractor.** Reddit (fixes a real failing group, needs credentials and a terms check), GitHub (cheap, quality only), arXiv (cheap, the API route is unverified) or none of them (build #15 or #11 first if the counts say so)?
4. **Reddit terms and credentials.** If Reddit: does the owner accept registering an app and keeping a credential in worker configuration? Has the owner read the current Data API terms for personal archiving?
5. **Where structured fields go.** Reuse the `Readability` result field names (keeps one shape) or give each extractor its own result shape (simpler to write, harder to read in the UI)?
6. **PDF text for arXiv.** Allow non-HTML content in the fetch step (a contract change) or stop at the abstract?

PR proof: not applicable. This is a docs-only change (an options note and one link in DESIGN.md).
