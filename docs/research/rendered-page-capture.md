# Capture the rendered page from the browser extension: options

Issue: https://github.com/droosma/squirrel/issues/15. Status: options note. It picks no option. The owner decides.
Date: 2026-12-02. Scope: docs only. No code changed. PR proof: not applicable (docs only).

Labels: **[repo]** = checked in this repo (file:line). **[source]** = read in a primary source (URL given). **[check]** = I ran it today. **[assumption]** = not verified.

## 1. What happens today

- The extension reads only title, Open Graph tags and the canonical URL from the tab. It runs `readPageMeta` with `scripting.executeScript`. `extension/lib/capture.js:41-62`, `extension/popup.js:56`. [repo]
- The POST body has `url`, `title`, `text` (the og description), `note`, `tags`, `client`. No page body. `extension/lib/capture.js:88-100`. [repo]
- The manifest has `activeTab`, `scripting`, `storage`. Host access to the Squirrel origin is optional. `extension/manifest.json:12-13`. [repo]
- Firefox manifest declares `data_collection_permissions` `browsingActivity` and `websiteContent`. `extension/manifest.json:26-28`. [repo]
- D42 says the extension reads title, description and image "in the user's own session". D41 says no server-side fetch at capture and no reuse of the owner's Instagram session. `DESIGN.md:118-119`. [repo]
- The worker fetches the URL itself: one GET, honest user agent, no cookies, 5 MB limit, HTML only. `GenericHttpFetch` `src/Squirrel.Pipeline/GenericHttpFetch.cs:16-19`, `DESIGN.md` D45. [repo]
- Blocked fetches (401, 403, 451, 429 twice, login page), non-HTML or too large pages stop with `needs-extractor`. `src/Squirrel.Pipeline/GenericHttpFetch.cs:33`, `:109-124`. [repo]
- A thin extract (under the minimum text length) also gives `needs-extractor`. `src/Squirrel.Pipeline/ReadabilityExtract.cs:168`. [repo]
- Plan: `fetch` (writes `page.html`, `page.json`), `extract` (reads them, writes `text`, `title`), `summarise` (reads `text`, `title`). `docs/pipeline-contract.md:93-95`. [repo]
- A reprocess with `fromStep` `extract` or `summarise` starts there only when the content store holds the inputs. Else it runs the whole plan, which includes `fetch`. `docs/pipeline-contract.md:100`. [repo]
- The content store is a port: `SaveAsync`, `ReadAsync` of text by `(itemId, name)`. `src/Squirrel.Core/Ports.cs:44-52`. [repo]
  - Postgres: table `capture_contents`, key `(ItemId, Name)`, one `Text` column, cascade delete. `src/Squirrel.Adapters/Postgres/SquirrelDbContext.cs:69-73`, `:121-130`. [repo]
  - Azure has no content store (D47). `docs/pipeline-contract.md:16`. [repo]
- The API refuses a body above 1 MiB with 413 `body-too-large`. `src/Squirrel.Api.Web/RequestGuards.cs:12`, `:64`; `docs/capture-contract.md:78`. [repo]
- The server removes NUL characters from the text fields before it stores them. `docs/capture-contract.md:130`. [repo]
- A second item with the same URL is a new item. See `docs/research/duplicate-url.md` (issue #16). [repo]

## 2. Cheap checks

All run 2026-12-02 from this machine, with the honest user agent `Squirrel/1.0 (+personal archiver)`, 2 s apart. I did not look at the page content, so "200" does not prove real content. [check]

| Request | Result |
|---|---|
| `GET https://www.reddit.com/r/programming/.json` | 403, 189,908 bytes |
| `GET https://www.reddit.com/r/programming/` | 200, 8,411 bytes. Small. [assumption: a shell or interstitial, not the listing] |
| `GET https://www.instagram.com/p/C0000000000/` (an invented id) | 200, 535,329 bytes. [assumption: a JS shell. Real reel pages not tested, no login used] |
| `GET https://en.wikipedia.org/wiki/Squirrel` | 200, 581,417 bytes. A normal article already uses over half of the 1 MiB API limit [check] |

What this shows: a plain GET gets an answer on both sites, but the Reddit JSON route is blocked and the 200 bodies are probably not the content. It does not prove the issue's claim for real posts. A test with real post URLs and a rendered DOM from the extension is not done. [assumption]

Other checks I could not do:
- Karakeep's SingleFile path. I found no page in `karakeep-app/karakeep` docs (`docs/docs/03-configuration.md` fetched, no SingleFile or asset-size setting found) that describes it. DESIGN.md states that Karakeep does it (`DESIGN.md:230`). [assumption: the behavior and its size limits]
- SingleFile's own README (https://github.com/gildas-lormeau/SingleFile) says it is a web extension and a CLI that saves a page as one HTML file. I did not find a cookie or privacy statement in the parts I grepped. [source, partial]

## 3. Options

Common to options B, C and D: the page leaves the owner's browser and reaches the server. The server already holds the owner's notes and links, so the new data is the content of pages that the owner could see while logged in.

### Option A: do nothing

- What: keep D41/D42/D45. Blocked sites stay `needs-extractor`. The fallback in "Parked" stays: share a screenshot or recording (`DESIGN.md:237`).
- Changes: nothing.
- Cost: none.
- Risks: items from Instagram and Reddit stay thin. The owner reprocess does not help.
- Rules out: nothing.

### Option B: extension sends the rendered text (a small payload in the existing POST)

- What: `readPageMeta` also returns text that the extension extracts in the page (for example `document.body.innerText`, or Readability run in the page [assumption: the library would be bundled in the extension]). It goes in the existing `text` field or a new field.
- Changes:
  - Contract first: `docs/capture-contract.md`. The `text` field today carries the og description (`extension/lib/capture.js:94`). A longer `text` may need a new field, for example `pageText`, and a `schemaVersion` decision (v2 clients exist, `docs/capture-contract.md:128-132`).
  - Capture service: the item has no field for it today. Put it in the content store as artifact `text` (`src/Squirrel.Core/Ports.cs:44-52`), or in the item document. [assumption: the item document has a size limit in Cosmos; Cosmos item limit 2 MB, https://learn.microsoft.com/azure/cosmos-db/concepts-limits]
  - Pipeline: add a way to skip `fetch` and `extract` when the `text` artifact exists. The plan has no skip rule today (`docs/pipeline-contract.md:86-87`). `summarise` already reads `text` and `title` (`docs/pipeline-contract.md:95`).
  - Migration: none if only `capture_contents` rows are used. An item column would be a nullable additive column (CLAUDE.md expand/contract).
  - Azure (D47): capture can accept the field; with no content store, Azure drops it or stores it in the item. This is a decision for the owner (question 5).
- Cost: small. The text is far below 1 MiB for most pages. [assumption: long Reddit threads can exceed it]
- Risks: the extractor in the page loses structure and metadata (JSON-LD, `og:*`). Reprocess from `extract` cannot re-run with a better extractor, because only text is stored. Text from a logged-in view may hold private data (section 4).
- Rules out: nothing hard. A later move to option C stays possible.

### Option C: extension sends the rendered HTML (the DOM as it is in the tab) as a page artifact

- What: the extension sends `document.documentElement.outerHTML`. The server stores it as artifact `page.html`. The `fetch` step is skipped, and `extract` runs on it.
- Changes:
  - Contract first. Two sub-choices:
    - C1: the HTML in the JSON POST body. Limit is 1 MiB (`src/Squirrel.Api.Web/RequestGuards.cs:12`). The Wikipedia sample page is 581 KB before any JSON escaping [check]. Many modern pages are larger [assumption]. The extension must truncate or fall back.
    - C2: a second endpoint, for example `PUT /api/captures/{id}/page`, with its own size limit and content type. The 415 check allows only `application/json` today (`docs/capture-contract.md:77`), so the guard needs a defined exception.
  - `GenericHttpFetch` stays as it is. The runner must read `page.html` and `page.json` from the content store before `fetch` runs. `PipelineContext` already reads and writes those names (`src/Squirrel.Core/Pipeline/IHandler.cs:54-61`). `finalUrl` and `contentType` come from the client then, so the server cannot trust them. [assumption]
  - Pipeline contract: a new rule "artifact `page.html` present at the start of a `captured` run means skip `fetch`" and a new step history entry that says who supplied the page. Reprocess from `fetch` must choose: refetch from the server, or reuse the client page.
  - Adapters: `IContentStore` takes text only. HTML is text, so no port change. The shared adapter test suite needs no new behavior (CLAUDE.md). In-memory and Postgres work as they are. Cosmos has no content store (D47).
  - Migration: none. `capture_contents.Text` is an unbounded text column. [assumption: Postgres `text` type; the size limit is about 1 GB, https://www.postgresql.org/docs/current/datatype-character.html]
  - Worker: `Fetch:MaxBytes` (5 MB, `src/Squirrel.Pipeline/GenericHttpFetch.cs:19`) does not apply to a client page. A separate limit is needed.
- Cost: medium. A contract change, an upload route or a raised limit, a runner rule, tests in the extension and the server.
- Risks:
  - The HTML holds what the owner sees when logged in: names, messages, tokens in inline scripts, CSRF tokens. All of it lands in `capture_contents` and in backups. [assumption for what a given site embeds]
  - A client-supplied page is untrusted input to SmartReader and the `claude -p` call. The pipeline already treats fetched HTML as untrusted (`--tools ""`, D46, `DESIGN.md:128`). Same rule applies. A client can also forge a page for any URL. Only the owner can capture (allow-list), so the risk is low. [assumption]
  - It conflicts in spirit with D41 ("reusing the user's Instagram session ... breaks their terms"). The extension reads what the owner's browser already loaded, which is D42 as written. Whether the rendered DOM counts as "automated collection" under Instagram section 4.2 is not settled. See `docs/research/instagram-enrichment.md` section 2.1 for the terms text, and treat this as a legal question. [reading, no legal opinion]
- Rules out: nothing hard. Page artifacts of type C are a subset of option D.

### Option D: extension sends a single-file archive (SingleFile-style: HTML with CSS and images inlined)

- What: the extension, or the SingleFile extension, produces one self-contained HTML file. The server stores it as an archive artifact. It could be shown in the PWA later.
- Changes: all of option C, plus:
  - Size: images and fonts inline give pages of many MB. [assumption: typical size; I did not measure]. A new limit, a streamed upload, and storage in a bytea or file store. `IContentStore` is text only (`src/Squirrel.Core/Ports.cs:44-52`), so a binary or large-object port is a new port with a new adapter test suite (CLAUDE.md). Postgres size and backup growth follow.
  - New artifact names, for example `page.archive.html`. Delete cascade already covers rows (`src/Squirrel.Adapters/Postgres/SquirrelDbContext.cs:69-73`).
  - Extension: bundle SingleFile's code (license check needed, AGPL-3.0 per the repo; I did not verify the license text). [assumption] Or read the page without it.
  - A viewer in the PWA is a separate feature. Rendering stored third-party HTML needs a sandbox (`<iframe sandbox>`, CSP). [assumption]
- Cost: large.
- Risks: all of option C, plus more stored private data (images), storage growth, a new port.
- Rules out: nothing. It is the superset.

### Option E: the extension fetches the source-specific data (Reddit JSON, Instagram embed data) and sends the result

- What: instead of the whole page, the extension calls the site's own endpoint in the owner's session and sends a small structured result. This is a "client-side extractor".
- Changes: a source-specific extractor in the extension; a contract field for structured data (`DESIGN.md:236` parks source extractors and the Extractor port). Pipeline handler per source.
- Cost: medium per site. Breaks when the site changes. [assumption]
- Risks: it is automated access to a site's internal endpoints with the owner's session. This is the case that D41 and the Instagram terms warn about (`docs/research/instagram-enrichment.md` section 2.1). Reddit's Data API terms were not read for this note. [assumption]
- Rules out: nothing, but it ties the code to site internals.

## 4. Questions that apply to every option

### Privacy: what is in the page

- Cookies: `outerHTML` and `innerText` contain no cookies. The extension would not read `document.cookie` or the cookie store. [assumption: the extension code stays as designed; no `cookies` permission is in the manifest, `extension/manifest.json:12`]
- Personal data in the page: usernames of third parties (comments), the owner's own account name, hidden form fields, inline JSON state with tokens. Option C and D store all of it. Option B stores only the visible text.
- GDPR: a single-user personal archive probably falls under the household exemption, GDPR Art. 2(2)(c) (https://eur-lex.europa.eu/eli/reg/2016/679/oj). Sending page text to `claude -p` is already part of the pipeline (D46). [reading, not legal advice]
- Mitigations the owner can choose (each costs code): the user presses the button on each page (already so: `activeTab`); a preview of what will be sent; strip `<script>`, `<input type=hidden>` and `<meta name=csrf*>` before the upload; a per-site allow-list for page capture; a server setting to refuse client pages.

### Size

- API limit today: 1 MiB (`src/Squirrel.Api.Web/RequestGuards.cs:12`). Fetch limit: 5 MB (`src/Squirrel.Pipeline/GenericHttpFetch.cs:19`).
- Measured sample: 581 KB for one Wikipedia article [check]. Not measured: Reddit and Instagram real pages. [assumption]
- A raised limit applies to every `/api` route unless the guard has a per-route value. `RequestGuards` has one constant today.

### Trust

- A server fetch gives a page the server saw. A client page is what the client says. The extension is the owner's own code, and the allow-list limits who can post. `Auth:ExtensionOrigins` limits the origin (`docs/capture-contract.md:76`, `:492`). [repo]

## 5. Questions for the owner

1. **Is a full page needed, or only visible text?**
   - Text (B): small, simple, loses metadata and cannot be re-extracted.
   - HTML (C): re-extract later, better metadata, larger, more private data.
   - Archive (D): a real copy of the page, large, new port.
   - Source extractor (E): small and structured, breaks with the site, closest to the terms problem.
2. **How should the page travel?** In the JSON POST (1 MiB limit, no new route, truncation needed) or a separate upload route (more work, own limit, a content-type exception in the guard).
3. **Which sites?** All pages, or only sites where the server fetch fails (`needs-extractor`)? Sending only after a blocked fetch keeps most captures as they are, but needs a second round trip and a reprocess path from the extension. [assumption: no such path exists today]
4. **What does the owner accept to store?** Pages from a logged-in view hold third-party names and tokens. Options: store as is, strip scripts and hidden fields in the extension, or send text only.
5. **Azure (D47):** capture-only means the target can accept the field, but has no content store. Options: accept and drop the page, accept and keep it in the item (size limit), or refuse it with a clear error so the extension tells the user.
6. **Reprocess rule:** when the owner presses "Reprocess", should `fetch` refetch from the server, or reuse the client page? The first can lose the content again. The second keeps a stale page.
7. **Legal review:** does the owner want the Instagram review in `DESIGN.md:237` done before any option that stores Instagram DOM content (C, D, E)?
8. **Duplicate URL (#16):** a client page for a URL that already exists. Does it replace the stored page, add to the item, or create a new item? This depends on the answer in `docs/research/duplicate-url.md`.
