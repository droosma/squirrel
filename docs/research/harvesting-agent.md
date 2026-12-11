# Harvesting agent: options for collecting content from sources

> History note (D87): this document is a dated snapshot written when the base OS was Alpine. Alpine, `apk`, OpenRC and musl references below are history. The base OS is now Ubuntu 24.04 LTS (DESIGN.md D87).

Date: 2026-12-02. Issue: #22. Scope: options note only. No code or contract change. The owner decides; this note picks no option.
Labels: **[assumption]** = not checked against code or a primary source. Code references are to this repo at `ccfcad2`.
Related: [per-item-behaviours.md](per-item-behaviours.md) (hooks per item), [instagram-enrichment.md](instagram-enrichment.md) (yt-dlp, logged-out limits), DESIGN.md "Ingestion ideas" (RSS, importers).

## 1. What the ticket asks

"An agent that reaches into sources and collects content", for example Agent-Reach. Raised 2026-11-29; revisit "after capture polish and content collection" (DESIGN.md, Parked). Both are built (D39–D46).

The ticket does not say: which sources, whether the agent acts on a schedule or on demand, whether it uses the owner's logins, or whether it may save items without the owner choosing them. Those are in "Questions for the owner".

## 2. Facts about Agent-Reach (primary source: its own repo)

Read through `gh api` on 2026-12-02. Repo `Panniantong/Agent-Reach`, MIT, created 2026-02-24, last push 2026-11-24.

- It is a Python CLI (`agent-reach <channel> <action>`, `agent-reach read <url>`). Output is one JSON object per command (`docs/install.md`).
- Default channels: bilibili, v2ex, github, youtube, web. Optional: xiaohongshu, xueqiu, boss, xiaoyuzhou, linkedin, reddit. Experimental: twitter, facebook, instagram. Optional and experimental channels need a login (README, "支持的平台").
- It wraps other tools per channel, with a fallback order: web reading uses Jina Reader, then Exa. YouTube uses yt-dlp (`pyproject.toml` pins `yt-dlp[default]==2026.8.19`). The README names bili-cli, OpenCLI and boss-agent-cli as well.
- For logged-in channels it copies that site's login from the owner's Chrome into its own browser profile under `~/.agent-reach/`. The README says the copied login is usually the main account and advises a secondary account, because "platforms may restrict accounts used for automation" (`docs/README_en.md`, "Security").
- It is read-only by its own statement: search and read, no posting.
- Install: `uv tool install <GitHub release zip>` and `agent-reach setup`. The README warns that the PyPI package of the same name is a different project.
- It is built to be driven by an interactive agent that follows its installed skill. It has no scheduler, no store and no dedup (grep of README and `docs/install.md`; the repo tree was listed but not read in full **[assumption]**).

## 3. Facts about this repo that decide the options

- **Capture is one URL per item, posted by a signed-in person.** `CaptureRequest` has `Id`, `Url`, `Title`, `Text`, `Note`, `CapturedAt`, `Client`, `Tags` (`Contract.cs:10-18`). The client makes the id, so a retry is safe. `docs/capture-contract.md:121` says so.
- **Auth is a browser cookie.** The self-hosted host uses cookie auth with OAuth login (`SquirrelAuth.cs:41-48`; D26). A grep of `src/Squirrel.Api.Web` for `Bearer` finds nothing. So a headless harvester has no way to call the Capture API today **[assumption: other auth code outside that folder was not checked]**. Any option that posts from outside needs a credential type the contract does not have.
- **A queue job needs an item.** `ProcessingMessage` has a required `ItemId` (`Contract.cs:144-149`). The worker poisons any job whose `Kind` is not null (`JobProcessor.cs:76-82`). `docs/pipeline-contract.md:39` says "No other kind exists yet". So a "harvest this source" job does not fit the message today: it has no item.
- **A handler works on one item.** `IHandler` declares `Inputs`, `Outputs` and `CanHandle(CaptureItem)` (`IHandler.cs:26-32`). The plan is `fetch`, `extract`, `summarise` (per-item-behaviours.md §2). A handler cannot create new items.
- **The fetch handler is deliberately narrow:** one GET, honest user agent `Squirrel/<version> (+personal archiver)`, no cookies, SSRF checks (`GenericHttpFetch.cs:37-60`; D45). D41 rules out reusing the owner's Instagram session or posing as a crawler.
- **Source types are a fixed list** (`SourceTypes.cs`: github, arxiv, youtube, reddit, instagram, podcast, web). Extractors for them are parked (DESIGN.md, Parked).
- **The worker refuses Cosmos** (`WorkerSetup.cs:16-19`) and D47 stops pipeline work on Azure. So every option that runs inside Squirrel is self-hosted only. Azure would see only what the Capture API receives.
- **The Claude CLI runs with no tools, no MCP and no settings files** (D46). An agent that browses is the opposite of that call. It needs a different, separately reviewed Claude call **[assumption: D46 is a design choice, not a hard limit]**.
- **Legal and terms.** D41 and the Instagram row in Parked tie "reaching into" logged-in sources to a terms review. Agent-Reach's own README gives the same warning for its login channels.

## 4. Options

### Option 0: no agent; grow the extractors and importers

**What it is.** Close the gap with items already on the list: source-specific extractors, RSS with an interest filter, importers (DESIGN.md "Ingestion ideas", Parked). The owner still chooses what to save, or a feed does.

**What changes.** Nothing new for this ticket. Each extractor is a handler plus a `CanHandle` on `SourceType` (`IHandler.cs:32`). RSS needs a timed source: see Option 2 for the item-less job problem.

**Cost.** One handler per source **[assumption: size not measured]**. Handlers keep the honest user agent and no-cookie rule.

**Risks.** Coverage grows one source at a time. Logged-in sources (X, Reddit search, Instagram) stay out of reach.

**Rules out.** Nothing. It does not stop Options 1 to 3.

### Option 1: external harvester that posts to the Capture API

**What it is.** The agent (Agent-Reach, or the owner's own Claude Code session with it) runs outside Squirrel, on the owner's machine or a separate box. It finds content and calls `POST /api/captures` with `url` and optional `title`, `text`, `note`, `tags`. Squirrel's pipeline then fetches, extracts and summarises as for any share.

**What changes in the code.**
- Contract: a way to authenticate a non-browser client (for example a per-client token) and a `client` value such as `harvester/1` (`capture-contract.md:127` already has the `client` field). The auth section is host-neutral (D36), so the new credential must work on both hosts, or the contract must say it is self-hosted only. Change the contract first (CLAUDE.md).
- Optional: a field or a tag that marks the item as harvested, so the owner can filter it. Tags exist (D39); a reserved tag needs no migration **[assumption]**. A new column would be an additive nullable column (D31).
- Ports, adapters, pipeline: none. If `text` is sent, the fetch step still runs against the URL **[assumption: not checked whether a client `text` skips fetch]**.
- Azure: it works, because it is the Capture port (D47 allows capture on Azure). The credential must exist on the Functions host too, or Azure rejects it.

**Cost.** Small in Squirrel (one credential type and tests). The agent side is outside this repo, so its cost is the owner's time.

**Risks.**
- A long-lived token in an agent that reads untrusted web pages is a prompt-injection target. A page could make the agent post junk, or leak the token **[assumption: general risk of agents that read web content; not measured here]**. A token that can only create captures limits the damage. It must not read or delete.
- Volume. Nothing limits how many items the harvester posts. The queue runs one job at a time (`pipeline-contract.md:77`), and each item costs a Claude call (D46). A cap or a lane (D50) would be needed **[assumption]**.
- Dedup of harvested URLs depends on the open duplicate-URL decision (duplicate-url.md).
- Agent-Reach copies the owner's main-account logins into a profile on the harvester machine (README). That is outside Squirrel but is the owner's risk.

**Rules out.** Little. Squirrel stays unaware of the agent. Later, Option 2 or 3 can replace the external agent without changing the capture contract.

### Option 2: harvest jobs inside the worker (source adapters)

**What it is.** A new queue `kind` (for example `harvest`) with a source config (a feed, a subreddit, a GitHub search, a channel). A timed trigger enqueues the job. A harvest handler lists new links and creates capture items itself. Each created item then goes through the normal plan. It overlaps with the RSS idea in DESIGN.md.

**What changes in the code.**
- Contract: `pipeline-contract.md` must define the kind. `ProcessingMessage` needs an optional source id, and `ItemId` is required today (`Contract.cs:144-149`). Making it optional is a message contract change that the previous release must tolerate (expand/contract; an old worker poisons unknown kinds, `JobProcessor.cs:76-82`, so a mixed deploy would poison harvest jobs **[assumption: deploy order not checked]**).
- Core: a new port or handler type that creates items. `IHandler` works on one existing item (`IHandler.cs:32`), so this is a new kind of handler, not an addition **[new type]**.
- Store: a `sources` table (config, cursor, last run) and an `origin` column or tag on items. Both are additive (D31).
- Scheduler: a timer in the worker host. The worker has none today (**[assumption: not checked]**).
- Adapters: Postgres only in practice (D47). Cosmos gets nothing.
- Which agent logic runs in the handler: plain HTTP code per source (like the fetch handler), or a call to a tool such as Agent-Reach.

**Cost.** The largest of the in-repo options: contract, a new port, a source store, a scheduler and per-source code **[assumption: estimate, not measured]**.

**Risks.**
- The honest-fetch rule (D41, D45) limits it to public, logged-out sources. Logged-in sources need a separate decision on terms and on where cookies live.
- The "interest filter" is open (DESIGN.md). Without it, the archive fills with everything a source publishes.
- Rate limits and bans hit the home IP.

**Rules out.** It fixes the idea that Squirrel pulls content itself. A later move to an external agent (Option 1) is still possible, but the source store and scheduler would be dead weight.

### Option 3: Agent-Reach (or a similar CLI) as a tool inside a handler

**What it is.** A handler shells out to `agent-reach read <url>` (or a channel action) for sources the plain fetch cannot read: YouTube transcripts, Reddit, X. Output goes to the content store as the `text` artifact. It is an extractor backend, not an agent that decides what to collect.

**What changes in the code.**
- Handler: a new handler for `fetch` or `extract` with `CanHandle` on `SourceType` (`IHandler.cs:32`). It declares `Outputs` as `GenericHttpFetch` does (`GenericHttpFetch.cs:56`). No port change.
- Deployment: the self-hosted LXC (D32) is Alpine with "no compilers, only needed packages" (D33). Agent-Reach needs Python 3.10+ and `uv` (README badge and `docs/install.md`), plus the tools it wraps. This enlarges the attack surface. Alpine and musl compatibility of the wrapped tools was **not checked**.
- Config hash: the config text of the handler should include the tool version, because the hash is built from handler name, version and configuration (D51).
- Azure: nothing (D47).

**Cost.** Small in code. Larger in operations: a Python toolchain in the LXC, updates for fast-moving scrapers (the README says platforms change often), and a pin policy like D12 for the Claude CLI.

**Risks.**
- Third-party services see Squirrel's URLs: the README names Jina Reader and Exa as web readers. That sends the owner's saved URLs to those services. It conflicts with a "personal archiver" privacy stance **[assumption: the owner has not stated that stance for URLs]**.
- Logged-in channels copy a Chrome login (README). On a server LXC there is no Chrome, so login channels may not work there at all **[assumption: not tested]**.
- It does not decide what to collect. It does not answer the ticket by itself.

**Rules out.** Ties the extractors to one external project's channel list. Native extractors (Option 0) stay possible and can replace it per source.

## 5. Comparison

| | Option 0 | Option 1 | Option 2 | Option 3 |
|---|---|---|---|---|
| Who picks what to collect | Owner or feed | External agent | Source config in Squirrel | Owner (tool only reads) |
| Contract change | None | Auth for a non-browser client | Queue message, source config | None |
| Migration | None | Optional additive column | Additive tables | None |
| Runs on Azure | Capture only | Capture works | No (D47) | No (D47) |
| Logged-in sources | No | Yes, on the agent's machine | Needs a decision | Hard on a server **[assumption]** |
| Main new risk | Slow coverage | Token and agent injection | Scope, scheduler, filter | Python toolchain, third-party services |

## 6. Cheap checks run

| Check | Result |
|---|---|
| Agent-Reach repo, license, activity | MIT; created 2026-02-24; last push 2026-11-24 (`gh repo view`, 2026-12-02) |
| What it needs to run | Python 3.10+, `uv`, `yt-dlp` pin; install by GitHub zip (`pyproject.toml`, `docs/install.md`) |
| Does the repo have a way for a headless client to post captures | No bearer or token scheme in `src/Squirrel.Api.Web` (grep); cookie auth only (`SquirrelAuth.cs:41-48`) |
| Does a queue job without an item fit | No: `ItemId` required, other kinds are poisoned (`Contract.cs:144-149`, `JobProcessor.cs:76-82`) |
| Install and run Agent-Reach here | **Not run.** `uv` is not installed in this environment. Its setup copies browser logins and installs third-party tools, so it needs the owner's approval. Its behaviour on Alpine is unverified. |

## 7. Questions for the owner

1. **What do you want the agent to decide?**
   - (a) Only read and clean pages I pick: Option 3 or Option 0. The ticket's "agent" part then stays unbuilt.
   - (b) Find links for me from sources I name (feeds, subreddits, repos): Option 2, or Option 1 with a script.
   - (c) Browse and judge what interests me: Option 1 with an LLM agent, or a new, separately designed Claude call. Largest risk and cost.
2. **Where does it run?** Outside Squirrel (Option 1): no change to the LXC, works with the Azure capture target, needs a credential. Inside the worker (Options 2, 3): one process and no token, but Python and scrapers in the hardened LXC (D33), and no Azure.
3. **Do logged-in sources count?** Yes: you must accept login copies and terms risk (D41, Parked: Instagram), and a secondary account is advised by Agent-Reach itself. No: only public, logged-out sources, which fits D45 and the honest user agent.
4. **May harvested items enter the archive without your approval?**
   - Yes: items appear as normal captures, marked with a tag. Volume and Claude cost need a cap.
   - No: a "proposed" state you accept or drop. That needs a new status in the contract and the PWA.
5. **If Option 1: what credential?** A per-client token (new contract section, new storage) or a short-lived one the PWA mints. Both need the Functions host to match, or the contract says self-hosted only.
6. **Third-party readers (Jina Reader, Exa) in the path?** Allowed: simpler and wider coverage. Not allowed: no Agent-Reach web channel, so Option 3 covers fewer sources.
7. **Order against the other ideas?** RSS, importers and source extractors share the same pieces (item creation, dedup, an interest filter). Decide whether this ticket waits for them or leads them.

PR proof: not applicable (docs only).
