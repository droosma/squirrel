# Squirrel: design decisions

Status: decisions from the design session on 2026-11-27, updated after an adversarial review (see "Review log").
2026-11-28: added the self-hosted target (D24–D34). It is the first target. The Azure target is parked until the user is happy with Squirrel locally.
The capture path (PWA + Capture API) is built and tested; see PROGRESS.md and HANDOFF.md.

## What Squirrel is

Squirrel is a personal tool. You share a link from your Android phone and add a short note.
A backend stores the item, fetches its content and writes a summary.
Later versions link items in a knowledge graph and produce digests, audio and research.

## v1 scope

v1 is **capture + summary**:

1. Share a link from any app to the Squirrel PWA and add a note.
2. The backend stores the capture and queues it.
3. A pipeline fetches the content and writes a summary with Claude Code.
4. The PWA shows a list with status, note and summary, filterable by source type and status.

Items that the generic fetch cannot read (for example Instagram reels) get the status `needs-extractor`.
They stay in the list with your note and URL. When a matching extractor ships, we reprocess them.

## Architecture

```
Android share sheet
  -> PWA (Web Share Target) on Azure Static Web Apps, Free plan
       anonymous: manifest, icons, service worker, app shell
       service worker: save share to IndexedDB with a client-generated id,
                       303 to the note page, then sync to /api
  -> Capture port: SWA managed Functions (.NET 10 isolated, HTTP only)
       route rule: /api/* requires role "owner"; the Function checks the role too
       -> CaptureStore port  (adapter: Cosmos DB for NoSQL + Blob for large text)
       -> ProcessingQueue port (adapter: Azure Storage Queue, message TTL -1)
  -> Pipeline worker: .NET 10 + pinned Claude Code CLI image,
     event-driven Azure Container Apps Job (visible messages only, 1 execution at a time)
       Router (source type, intent) -> steps -> handlers
         Fetch      : GenericHttpFetch v1
         Extract    : Readability v1 (thin content -> needs-extractor)
         Summarise  : ClaudeCodeHeadless v1 (claude -p, content on stdin, empty working dir)
       each step writes { handler, version, result } to the item
       failures: retry up to max dequeue count -> status "failed" + poison queue
  -> Sweep (scheduled job): re-enqueue items stuck in "captured"
  -> PWA list view reads from the store through /api
```

## Decisions

| # | Decision | Why |
|---|---|---|
| D1 | v1 = capture + generic summary | Gives value from week one and proves the whole pipeline. |
| D2 | Unreadable items are parked with status `needs-extractor` | Nothing is lost. Reprocessing fills them in later. |
| D3 | Client = PWA with Web Share Target. On Android, read the URL from the `text` field (or `title`), because Android leaves `url` empty. Flow: the service worker saves the share, redirects (303) to a note page, then syncs | One web app is both the share target and the list view, also on desktop. No Play Store. Which Android browsers can install the PWA and appear in the share sheet: [docs/research/android-browser-install.md](docs/research/android-browser-install.md). |
| D4 | Ports in v1: Capture (inbound), CaptureStore and ProcessingQueue (outbound) | You can swap clients, store and queue without changes to the core. Nothing speculative. |
| D5 | Processing = one in-process pipeline runner with an `IHandler` contract and a handler registry | Handlers are easy to add, swap and test. One process is easy to debug. |
| D6 | Every step stores its result with handler name + version | You can rerun one step with a new handler version and compare old and new output. This also implements D2. |
| D7 | Backend language = .NET 10 (C#), isolated worker | Matches your other projects, including Stryker mutation testing in the PR flow. .NET 8 and 9 isolated lose support on SWA on 2026-11-10. |
| D8 | Budget = near-zero idle cost | Pay per use only. No services that bill while idle. |
| D9 | CaptureStore adapter = Cosmos DB for NoSQL, large text in Blob Storage | One JSON document per item, queryable by status and source type. Free tier if available, else serverless. |
| D10 | Auth = SWA built-in Entra ID login. Route rules require `authenticated` on `/api/*`. The Function allows only users on an allow-list (`Auth__AllowedUsers`, `provider:userDetails`, set from a GitHub environment variable). Block `/.auth/login/github`. Manifest, icons, service worker and app shell stay anonymous | The built-in provider lets any Microsoft account sign in, so login alone is not enough. An allow-list is simpler than an SWA invitation role for one user (decided 2026-11-27, may be revisited). Full-site auth can stop PWA install, and then the share target does not appear. |
| D11 | The service worker saves every share to IndexedDB with a client-generated id before it posts. The 10 minute promotion to sync applies only to a share with `seen: true`, set by the first trusted input on its note page. An unseen share waits on the list for Save or Discard, because another site can POST to `/share-target` (S1). The id is the Cosmos item id, so a retry cannot create a duplicate. No 401-to-login redirect on `/api/*`. Retry when the app opens, or with Background Sync. On 401 the PWA shows "log in to sync" | A share must never be lost. A redirect would hide the 401 from `fetch`. |
| D12 | Summarise handler = `ClaudeCodeHeadless`: the unmodified Claude Code CLI with your own `claude setup-token` token (`CLAUDE_CODE_OAUTH_TOKEN`). Pin the CLI version in the image. Do not use `--bare`. A smoke test fails the image build on an auth error | Uses your Claude subscription. Same pattern as `D:\pool\DeveAgentManager`. `--bare` will become the default for `-p` and ignores the OAuth token. |
| D13 | Claude Code worker host = Azure Container Apps Job, event-driven on the queue, scale to zero. Count visible messages only (`queueLengthStrategy=visibleonly`, to verify). Max 1 parallel execution. Token in Key Vault. Image in a registry with no fixed fee | Runs when the home lab is off. No idle cost. Counting invisible messages would start a new run every poll while an item is in process or in back-off. |
| D14 | The whole pipeline runs in that container. Functions hosts only the Capture port | One host and one retry model. Keeps D5 intact. Fits the HTTP-only limit of managed Functions. |
| D15 | v1 output = PWA list with filters | Least to build. Digests wait until there is enough data. |
| D16 | Name = Squirrel | Correct spelling of the idea. Used for repo, resources and PWA. |
| D17 | Capture API = SWA managed Functions on the Free plan, with connection strings in app settings | A linked (bring-your-own) Function app needs the Standard plan, which has a fixed monthly cost (D8). Managed Functions have no managed identity and no Key Vault references, so the Cosmos and queue connection strings sit in app settings. |
| D18 | Failure model: handlers are idempotent (a step result is keyed by item + step + handler version). After the max dequeue count, the item gets status `failed` with a reason, and the message goes to a poison queue | Without this, one bad item retries forever and burns the free compute grant. |
| D19 | Queue messages never expire (TTL -1). A scheduled sweep re-enqueues items that stay in `captured` too long. The PWA has a "Reprocess" action | Store-then-enqueue is not atomic, and the default TTL is 7 days. Without a sweep, a failed enqueue or a broken worker leaves items stuck forever. D2 needs the same reprocess path. |
| D20 | A Claude Code auth failure sets status `blocked-auth`, which the PWA shows. Record the token expiry date and renew it yearly | The token is valid for one year. An expired token must not fail silently. |
| D21 | Treat fetched web content as untrusted input to the agent: pipe it on stdin, run in an empty working directory, use `--permission-mode dontAsk` with no extra tools, and render summaries as text, not HTML | Page text can contain prompt injection. Without `--bare`, Claude Code loads `CLAUDE.md` and hooks from the working directory. |
| D22 | Thin content rule: if the fetch is blocked, or the extracted text is below a minimum length, set `needs-extractor` and do not summarise | Many sites block datacenter IP addresses or need JavaScript. A summary of a block page looks like real output. |
| D23 | The `FoundryLlm` adapter is the planned exit for the Summarise step, built right after v1 | A CLI change or a subscription limit can stop D12. The handler contract makes the switch a config change. |

## Deployment targets (decided 2026-11-28)

Squirrel has two targets from one codebase. They differ only in the host, in the adapters selected by configuration, and in the infrastructure code.
The business logic (Core, pipeline handlers, contract, PWA) does not know which target it runs on.

| Concern | Self-hosted (first) | Azure (parked) |
|---|---|---|
| API host | `Squirrel.Api.Web`: ASP.NET Core, also serves `web/` | `Squirrel.Api` on SWA managed Functions (D17) |
| Login | The app itself: OAuth with Microsoft account and/or GitHub, cookie session | SWA built-in login (D10) |
| Authorization | Allow-list (`provider:identity`) + app policies that mirror `staticwebapp.config.json` | Allow-list + SWA route rules |
| Store | PostgreSQL adapter | Cosmos DB adapter (D9) |
| Queue | PostgreSQL jobs table | Storage Queue adapter |
| Pipeline worker | Native service in the same LXC | Container Apps Job (D13) |
| Infrastructure | Proxmox one-liner installer + Alpine LXC | Bicep + GitHub deploy workflow (`infra/`) |

| # | Decision | Why |
|---|---|---|
| D24 | Two targets, one codebase. Self-hosted first; Azure parked until the user is happy locally | Iterate on functionality at home at no cloud cost. Ports and adapters keep the targets apart. |
| D25 | Two API hosts share the endpoint code: Functions (Azure) and ASP.NET Core (self-hosted). Use the Functions ASP.NET Core integration types or a host-neutral endpoint layer, so a host is a thin wrapper. **Identity enters the shared code only as a value `(provider, userId)` passed by the host.** Only the Functions host reads `x-ms-client-principal`; the web host ignores it. Test: a forged `x-ms-client-principal` on the web host gets 401 | A host change must not touch endpoint logic. Nginx and Cloudflare do not strip that header, so reading it on the web host would let anyone pass the allow-list (review 2, finding 1). |
| D26 | Self-hosted login = the app does OAuth itself (Microsoft account and/or GitHub) with a cookie session (the app is its own BFF). GitHub through `AspNet.Security.OAuth.GitHub` (not built in) or the generic OAuth handler. Cookie: persistent (`IsPersistent`), 90 days sliding, redirects turned off in the cookie events so `/api` answers 401/403, not a redirect (.NET 10 has no `DisableCookieRedirect()`). Persist ASP.NET Data Protection keys (S1: a folder; S2: Postgres). Forwarded headers: only the nginx address in `KnownProxies` | Sidesteps an auth proxy. A short or session cookie would stop background sync, like Cloudflare Access would (D27). Keys must survive restarts. |
| D35 | The allow-list keys on **immutable ids**, never on email or user name: GitHub numeric `id`, Microsoft `tid` + `oid` (or `sub`), SWA `userId` on Azure. Entries look like `github:12345678`. Names are for display only. This replaces `provider:userDetails` in D10 | Email and user names can change or be claimed by someone else (Microsoft: "Never use claims like `email`, `preferred_username` or `unique_name` … to determine … access"; GitHub: an old user name "becomes available for anyone else to claim"). |
| D36 | The web host serves the same auth surface as SWA: `/.auth/login/{provider}`, `/.auth/logout`, `/.auth/me` (same JSON shape, `clientPrincipal`), and the `/share-target` fallback. The PWA stays unchanged. The contract's auth section becomes host-neutral | The PWA calls these SWA routes today (`web/lib/page.js`, `web/sw.js`). Copying the surface is the smallest change that keeps the PWA target-neutral. |
| D27 | Network = the user's existing setup: pihole split DNS sends the hostname to nginx (Let's Encrypt already configured) on the LAN; Cloudflare Zero Trust tunnel from outside; one hostname both ways, so one OAuth redirect URI. Cloudflare must not put its own login (Access) in front of the PWA shell or `/api` | A login in front of the manifest breaks PWA install (same failure as the authenticated dev tunnel, 2026-11-27) and stops background sync when the Cloudflare session expires. The app does the auth. |
| D28 | Store and queue adapters per target: PostgreSQL (self-hosted) and Cosmos DB + Storage Queue (Azure). Both implement the same ports. One shared adapter test suite runs against Postgres and the Cosmos emulator | Drift is allowed only inside an adapter. The shared tests define the behavior: create-if-absent returns the existing status, newest-first order, filters, opaque page tokens, enqueue/dequeue/poison. |
| D29 | Postgres queue = a jobs table with a **lease**: claim in a short transaction (`FOR UPDATE SKIP LOCKED`, increment `attempts`, set `visible_at = now() + lease`), commit, then do the work, then delete or release. After the max attempts the worker calls `PoisonAsync` (the queue does not poison by itself) and sets the item to `failed`. The `IProcessingQueue` port gains claim/complete/abandon, and the shared adapter tests cover them | Holding the row lock during a long Claude run keeps a transaction open for minutes, and a crash rolls back the attempt count, so a bad item would retry forever (review 2, finding 3). |
| D30 | Postgres migrations = EF Core (Npgsql). CI builds a migration bundle executable (`dotnet ef migrations bundle --target-runtime linux-musl-x64`, framework-dependent on the apk runtime like D32, ~52 MB) per release. Proven on alpine:3.23 against Postgres (S2). The update script runs it before it restarts the services | A separate, versioned migration step, built by GitHub, with no SDK on the server. |
| D31 | Migrations are expand/contract: release N must keep working on the schema of release N+1. A destructive change (drop or rename) takes two releases. Additive changes must also be safe for the old release: a new column is nullable or has a default. The rule is in `CLAUDE.md` for agents | Updates and rollbacks stay safe. A NOT NULL column without a default would break the old release (review 2, finding 13). |
| D32 | Self-hosted platform = an unprivileged Alpine Linux LXC (3.21+) on Proxmox with everything installed natively (no Docker, no nesting): Postgres on localhost, .NET apps published **framework-dependent** on the `apk` ASP.NET Core 10 runtime, the Claude Code CLI from Anthropic's signed `apk` repository (`apk add bash claude-code`), OpenRC services. At least 4 GB RAM (Claude Code requirement) | No nesting keeps the LXC isolation intact. A framework-dependent app gets .NET security patches through `apk`; a self-contained app does not roll forward (review 2, finding 5). |
| D33 | Hardening ("chiseled" spirit, not the literal image): one non-root user per service, no compilers, no SSH (use `pct enter`), only needed packages, read-only app folders, firewall allows only nginx to the app port. Updates: a cron job runs `apk update && apk upgrade` and restarts the affected services; `claude-code` is pinned in `apk` and its self-update is off (`DISABLE_UPDATES`), so D12's pin holds | Reduces the attack surface. Alpine has no stable auto-update tool (`apk-autoupdate` is only in edge/testing), and a plain upgrade restarts nothing. |
| D34 | Installer UX like the community-scripts Proxmox helpers: one command on the Proxmox host creates the LXC with defaults you can override, installs and hardens it, asks for the config (hostname, allowed user ids, OAuth client ids and secrets, Claude token), and has an update mode: fetch the release into a new versioned folder, install the .NET runtime that the release names, run the migration bundle, switch a `current` symlink, restart. Rollback = switch the symlink back (D31 keeps the schema compatible) | Deploy, update and roll back in one command. Rollback needs the old binaries on disk (review 2, finding 13). |
| D37 | Operations: Proxmox `vzdump` backup of the LXC on a schedule plus a nightly `pg_dump` inside it; one restore test before real use. A `/health` endpoint (API, DB, worker heartbeat, disk) for a monitor. Dumps and backups count as secrets (they hold the cookie keys and tokens). Record expiry dates next to each other: Claude token (1 year, D20) and the Entra client secret (max 24 months) | One LXC holds all data, the queue, the keys and the secrets. Without backup and a health signal, a dead worker or full disk goes unnoticed (review 2, findings 4 and 12). |
| D38 | Network hop: cloudflared points at nginx, not at the app, so both paths enter through nginx. The nginx-to-LXC hop is plain HTTP on the LAN (accepted for a home LAN) | One entry point, one `KnownProxies` address (review 2, finding 9). |

## Capture polish (decided 2026-11-29)

Based on `docs/research/capture-ux.md`. The user: "go with the research … we can always refine later".

| # | Decision | Why |
|---|---|---|
| D39 | Flat tags only, no categories. Tags are optional and never block the save. Suggestions on the note page as tap-to-add chips: recent, frequent and same-site tags from a cached `GET /api/tags`; adding a new tag is easy; normalization rules from the research (section 4.4). Later LLM suggestions prefer existing tags. Amended 2026-12-02 (owner decision): the summary step may also propose up to 3 new tags. Each is normalized and matched to the existing tags first (case, plural, hyphen and space variants). The result marks each suggestion `existing` or `new`; the list shows them as tap-to-add chips and applies none without a tap | Filing at capture costs time and search does most re-finding (Whittaker 2011). Showing existing tags makes people reuse them (Golder & Huberman 2006). Unlimited AI tags create near-duplicates (Karakeep #111). |
| D40 | Edit later: note and tags can be edited after sync; items can be archived or deleted. The list gets search (note, title, URL), a tag filter and an "untagged" filter | Organize later instead of at capture. |
| D41 | Preview at capture uses what the share already gives (title, text) and, on desktop, what the extension reads from the page. No server-side fetch at capture. A server-side fetch of Reddit/Instagram metadata from the home server is tested later in the worker phase, with an honest user agent | The PWA cannot read Instagram/Reddit pages (CORS). Reusing the user's Instagram session or posing as a crawler breaks their terms. |
| D42 | Desktop capture = a browser extension (Chromium MV3, Firefox-compatible where cheap) that reads the current page's title, description and image in the user's own session and posts to the same Capture API | Uses the user's own browser view, so blocked sites still give a preview. A bookmarklet cannot read as much. |
| D43 | Contract v2 (`schemaVersion` 2): `tags[]`, `archivedAt`, update and delete endpoints, `GET /api/tags`, search parameters. The server still accepts v1 bodies, because shares queued offline on the phone are v1 | No capture may be lost during an upgrade (D11). |
| D44 | PWA updates: the web host embeds a content hash of the served PWA files in `/sw.js` (`Cache-Control: no-cache`, also `/version.json`), one cache per version. Navigations and static files come from the versioned cache, so a page and its scripts are always of one version (BUG-6, 2026-11-29). Only the first load, before a worker exists, goes to the network. A host without a version hash gets network first. The page checks for updates on open, on return and hourly. A new version activates at once when the page is hidden or the user has not tapped, clicked or typed since the page load (no time limit); else a bar at the bottom ("A new version of Squirrel is ready.", Reload) shows, and the next switch-away updates. A bar when the user already used the page. The note page and the edit form autosave a draft to IndexedDB | No manual reloads after a deploy, and no lost input. Sources: web.dev "The service worker lifecycle" (no blind `skipWaiting`/`clients.claim`), Workbox "Handling service worker updates" (page sends `SKIP_WAITING`, reload on `controllerchange`). |

## Content collection (built 2026-11-29)

| # | Decision | Why |
|---|---|---|
| D45 | Pipeline v1 = worker host `Squirrel.Worker` with handlers `GenericHttpFetch` v1 (one GET, honest user agent `Squirrel/<version> (+personal archiver)`, no cookies, at most 5 redirects, 20 s, 5 MB, HTML only, at least 2 s between requests, one retry on 429), `Readability` v1 (SmartReader + OpenGraph metadata, thin content below 500 characters = `needs-extractor`) and `ClaudeCodeHeadless` v1. Extracted text goes to a separate content store (Postgres table `capture_contents`, deleted with the item); the step result keeps `contentRef` + length. Cosmos has no content store yet (Blob later, D9), so the worker refuses `Store:Provider` Cosmos | D41 asks for an honest fetch. Keeping page text out of the item keeps list reads small. One process, one lease queue (D29). |
| D46 | Claude Code call: `claude -p` with the page on stdin, `--output-format json --json-schema` (summary + up to 5 tags), a fixed `--system-prompt`, `--tools ""`, `--permission-mode dontAsk`, `--permission-prompts none`, `--setting-sources ""`, `--strict-mcp-config`, `--disable-slash-commands`, `--no-session-persistence`, in a new empty temp folder; no `--bare`. Model `sonnet` by default (`Claude:Model`). Tag suggestions are only existing tags, stored in the step result, never applied | D21 without `--bare` (D12): no tools, no settings files (user hooks), no MCP servers. Verified on CLI 2.1.332: an invalid token gives `is_error` + `api_error_status` 401, no login gives "Not logged in"; both map to `blocked-auth` (D20). |

## Review decisions (2026-11-29)

From the security and architecture reviews (`docs/reviews/2026-11-29-review-backlog.md`).

| # | Decision | Why |
|---|---|---|
| D47 | Azure is a **capture-only** target: API, store and queue. The pipeline, content store and later graph/vector stores are self-hosted only. Stop adding pipeline behaviour to Cosmos | Every new port would cost double; the worker already refuses Cosmos. |
| D48 | Restructure now, before more extractors: a plan per item with outputs passed through the content store, a `capture_steps` table with run id and config hash, queue job `kind`/`lane` and lease renewal, and a contract split (client API vs internal pipeline) | Cheap while data is small; YouTube/podcast handlers and research runs do not fit the fixed fetch → extract → summarise shape. No DAG engine and no parallel workers yet. |
| D49 | Going public: MIT license; history squashed to one commit; Azure run logs, deployment records, the federated credential and the `production` environment deleted first | The history and old logs held Azure account identifiers. |
| D50 | Queue lanes and leases (ARCH-3, BUG-4, BUG-7): messages get optional `kind` (null = pipeline run) and `lane` (null = default lane). Claims are per lane; the worker polls `Worker:Lanes` in priority order in one loop. Storage Queue: one queue per lane (`captures-<lane>`), not a message field, because a receive cannot filter. New port operations `Renew` (the worker renews every third of `Worker:Lease`, now 2 minutes) and `Release` (abandon without counting the attempt; Storage sends a copy with `priorAttempts`). Shutdown releases the job and sets the status back. The sweep runs only when the queue is empty | A per-item "has a pending job" query is exact on PostgreSQL but impossible on a Storage Queue (no lookup by content), and the shared suite must hold for every adapter. "Only when empty" is exact on every adapter and never queues a duplicate; stuck items wait until a backlog is done. A short lease with renewal recovers a crashed run in minutes instead of 10. |
| D51 | Plan, artifacts and step history (ARCH-1, ARCH-2, BUG-9): the registry gives each item an ordered plan (one handler per step, no DAG). Handlers declare input and output artifacts; the runner stores the outputs of done steps in the content store (`page.html`, `page.json`, `text`, `title`), so any step can resume from stored artifacts (`fromStep` `fetch`, `extract`, `summarise`). The fetched HTML is now stored (it was memory-only in D45). Step results go to a new `capture_steps` table (history, run id, config hash = SHA-256 of handler name, version and configuration text) and, in this release, also to the old jsonb column. "No summary = failed" only when the plan has a summarise step; else the new status `processed`. Contract v3: `GET /api/captures` returns list items (no `text`, no `steps`), `GET /api/captures/{id}` returns the full item with the latest result per step, PATCH returns the list item | Expand/contract (CLAUDE.md): the migration copies the jsonb results into the history and the release writes both shapes, so a rollback to the previous release reads current steps. The next release stops writing jsonb; a later one drops it. Storing the HTML lets a new extractor version rerun without a second fetch. List reads no longer carry page text. |
| D52 | Worker robustness (BUG-2, BUG-3, BUG-8): one timeout covers the whole Claude Code process including the input write; a broken pipe still yields the output; stdout and stderr are read for auth and usage-limit messages. A usage or rate limit gives the new status `blocked-quota`: the job is released for `Worker:QuotaDelay` (1 hour) without counting the attempt. The worker writes a heartbeat every 30 s (`worker_heartbeats`); `/health` on PostgreSQL reports it (degraded after 2 minutes, HTTP 200) | Five quick failures after a usage limit marked a whole backlog `failed`; a limit is not the item's fault. A degraded, not unhealthy, worker keeps the web host's health green for the capture path, which works without the worker. |
| D53 | Requests the service worker never answers (`/api/*`, `/.auth/*`, `/icons/*`) bypass it through the Static Routing API (Chromium; other browsers ignore it), and a page that activates a new version at startup sends no sync message to the old worker | Chromium stops the old worker before it activates the new one; a request in that moment starts the old worker again and the activation then waits about 30 s. That made path A of D44 late and its reload could interrupt the user (FLAKY-1). Firefox 161 (real build, Selenium, same scenario as `update.host.mjs`, 3 runs, 2026-12-02): path A is active 0.7–1.0 s after the load without static routes, so no fix is needed there. Safari/WebKit: **not tested** (no macOS or iOS device here, and Playwright WebKit does not start without root libraries). |
| D54 | Installer hardening (INST-1 to INST-4): the host script runs from a tag and installs the release with the same tag. A missing or wrong `.sha256` stops the install, and a check of the GitHub build provenance follows (the release workflow attests the tarball). D55 moved this check from the host (`gh attestation verify`) into the container and lets `squirrel-update` get the latest release. Two service users: `squirrel` (web) and `squirrel-worker` (worker, the only reader of the Claude token), each with its own env file. Two database roles: `squirrel` owns the schema and runs the migrations from a root-only file; `squirrel_app` (both services) gets only DML, granted after every migration. The Claude Code process gets a minimal environment. nftables rejects outbound traffic to private, loopback, link-local and multicast addresses (DNS and DHCP excepted). Log folder owned by root, one log file per service, weekly logrotate. `AllowedHosts` = the public host name and loopback | A script piped from `curl` off a branch and a checksum from the same release prove nothing about the origin. One user and one owner role let a web host bug read the Claude token or change the schema. Egress rules are the second fence behind SEC-1. A root cron job that writes into a folder of a service user can be redirected through a symlink. |

Self-hosted phase plan:

| Phase | Content |
|---|---|
| S1 | `Squirrel.Api.Web` host next to the Functions host, shared endpoint code with identity passed in (D25). OAuth login (Microsoft + GitHub), immutable-id allow-list (D35), SWA-compatible auth surface (D36), cookie settings and Data Protection keys (D26), forwarded headers. Contract auth section updated first. |
| S1b | Early real-path test: run the web host (store still in memory or the Cosmos emulator) behind the user's nginx + Cloudflare hostname; install the PWA on the phone, log in, share. This is the main risk, so it comes before S2. |
| S2 | Postgres store and queue adapters with EF Core, lease-based queue (D29), migration bundle in CI, shared adapter test suite against Postgres and the Cosmos emulator. |
| S3 | Proxmox one-liner: Alpine LXC, native install, hardening (D33), config prompts, versioned update + rollback (D34), backups and `/health` (D37). |
| S4 | Deploy to the user's Proxmox, nginx + Cloudflare routes (D38), restore test, phone test. |
| Then | The pipeline worker as a service in the same LXC (fetch → extract → Claude Code summary, D18–D23). |

Self-hosted open items (after review 2):
- Claude Code CLI on Alpine — **confirmed**: Anthropic's signed `apk` repository, `apk add bash claude-code`, Alpine 3.19+ (code.claude.com/docs/en/setup).
- EF Core migration bundle as a self-contained `linux-musl-x64` executable — **unclear, probably works** (dotnet/efcore#29927 success; #37006 fails with Central Package Management). Test in CI in S2.
- GitHub OAuth provider — **confirmed not built in**; use `AspNet.Security.OAuth.GitHub` or the generic OAuth handler.
- Cloudflare — **use the tunnel without Access** on this hostname. An Access bypass on the shell and `/api` would leave nothing protected and unlogged.
- Release artifacts while the repo is private — **resolved**: the repository is public (D49). The release and its checks need no token (D55).

## Release decisions (2026-11-30)

| # | Decision | Why |
|---|---|---|
| D55 | The container gets and checks every release. The Proxmox host needs no GitHub CLI and no token. `squirrel-update` without options installs the latest GitHub Release (public API, `curl`, no token). `--version <tag>` and `--from <tarball>` stay. The first install uses the same code: `ct/squirrel.sh` pushes `squirrel.sh` and `squirrel-install.sh` from its own tag, and the installer checks the release before the package step. Checks, in order: `.sha256`, then `VERSION` = the tag's version, then `cosign verify-blob-attestation --new-bundle-format --type slsaprovenance1` (Alpine package) on the `.sigstore.json` bundle, with the certificate identity `https://github.com/<repo>/.github/workflows/release.yml@refs/tags/v<version>` and the issuer `https://token.actions.githubusercontent.com`. The release publishes the bundle next to each file. `--skip-provenance` skips only the cosign check | The user does not want the GitHub CLI on the Proxmox host. The Alpine LXC installs packages anyway, and `cosign` 2.6.3 is in Alpine 3.23 community. The GitHub attestations API serves the bundle as a snappy-compressed blob (`bundle_url`, `application/x-snappy`, `bundle` is null), and Alpine has no snappy tool, so the bundle ships as a release asset. The bundle need not come from a trusted place: cosign checks it against the Sigstore trust root. The identity pins the repository, the workflow and the tag, so a manual run (`refs/heads/main`) or a fork cannot pass. The version check stops a downgrade through an older, genuine tarball. The legacy JSON bundle path of cosign before 2.6.5 had an identity bypass (GHSA-fx35-mq7g-6g98). The new bundle format did not. cosign needs `tuf-repo-cdn.sigstore.dev`, and nftables allows public addresses |
| D56 | The browser extension ships in the same GitHub Release as `squirrel-extension-<version>.zip` (+ `.sha256`, `.sigstore.json`). `deploy/build-extension.sh` copies `extension/` without tests and tools and writes the tag version into `manifest.json` (stamp, not a mismatch check). The manifest has the public `key` of the extension signing key (the private key stays out of git), so the Chrome/Edge id is always `meggmfccnnkhiioojonkdoehhjmikmfl`. The Proxmox installer sets `Auth__ExtensionOrigins` to `chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl` by default (`SQUIRREL_EXTENSION_ORIGINS`) | One tag, one release, one version for server and extension. A stamp cannot fail a tag for a forgotten manifest bump. `Auth:ExtensionOrigins` is an exact-origin list (SEC-3), so it needs an id that does not change per install. Firefox still gives each install a random UUID |
| D57 | Release notes: `CHANGELOG.md` in Keep a Changelog 1.1.0 format. `release.yml` takes the section `## [<version>]` as the release body (`deploy/release-notes.sh`) and fails before the build when it is missing or empty | The user wants release notes with each tag. A missing section stops the release, so no release goes out without notes |
| D58 | Instagram items get an `extract` handler `InstagramCaption` that uses the post caption (from `og:title`, `og:description` or JSON-LD, found by the same metadata reader as `Readability`) as the text, with its own minimum length of 40 characters (D22 keeps 500 for web pages). No caption, no account (login wall) or a short caption: `needs-extractor`. The registry picks it before `Readability` for `sourceType` `instagram`. Transcript, comments and DMs stay parked (docs/research/instagram-enrichment.md) | Every Instagram share ended `needs-extractor` although the caption is in the fetched page. A caption is short by nature, so the 500 minimum of D22 rejects every one. The step makes no new request to Instagram (D41, D45), so the terms position does not change | Caption only: no audio, no comments. The metadata version rises from 2 to 3 because the JSON-LD `caption` and `description` now fill `description`: Readability items get a new config hash |
| D59 | A new optional pipeline step `links` after `summarise`, handler `GitHubLinks`, only for `instagram` items. It reads the stored caption and finds the repository behind "comment X and I'll send you the link": a `github.com/<owner>/<repo>` in the caption is checked with `GET /repos` and is `confirmed`; an `<Owner>'s <token>` in the caption is checked with `GET /repos/<owner>/<token>` (at most 2 tokens, not stop words) and is `confirmed`; a named author (`from`, `by`, `@`) goes to `GET /search/repositories` as `user:<author>` only, and the repositories whose name is a word of the caption are `confirmed` (amended: the first-words query found nothing on real captions; no caption word enters the query). Result: nullable item field `links` `[{url,status,title}]` (jsonb column, expand only). No Claude call, no request to Instagram. Optional `GitHub:Token` | The reason the owner saved the reel is the link. A deterministic step keeps the untrusted caption out of any prompt, and a search match is never shown as confirmed | The author heuristic is simple: a caption that names the author in another way gives no link. A GitHub rate limit gives a done step with no links; reprocess from `links` to retry |
| D60 | New nullable item field `displayTitle`, set by the worker at the end of a run: the title of the first `confirmed` link (`owner/repo`), else the extracted `title` artifact cut to 200 characters, else null. `title` keeps its meaning (as shared). The PWA shows `displayTitle`, else `title`, else `url`. Search (D40) also matches `displayTitle`. Owner decision 2026-12-02. Column `display_title` (expand only); Cosmos and Azure leave it null (D47) | An Instagram share has no shared title, so the list showed the URL for every reel | One more field to keep in step with `title`; a reprocess is needed for items processed before this release |
| D61 | Live progress of a run. (1) New nullable item field `progress` `{ step, index, total }` (index 1-based): the runner sets it with `UpdatePipelineAsync` before each step and clears it in the update that sets the final status (also `MarkFailedAsync`). (2) A WebSocket `/api/live` (task 2) pushes it to the PWA. (3) The host reads the running items from the store once per second. (4) The poll watch stays as the fallback. (5) Every running item in the list shows the bar. Column `progress` (jsonb, nullable, expand only); Cosmos and Azure leave it null (D47) | A run wrote a step row only when the step was done, so the PWA could not show which step runs | One extra item write per step; a per-second store read while a client is connected |
| D62 | Amends D60. `displayTitle` = the title of the first `confirmed` link (`owner/repo`), else the summary step's title, else the extracted `title` artifact cut to 200 characters, else null. The summary step asks Claude for a title of at most 80 characters that says what the page is about, cleans it like the summary, and stores it as the artifact `summary-title` (so a run from `links` keeps it). An empty title after cleaning is no title. `title` keeps its meaning (as shared). The page stays inside the nonce block (#118); the title is shown as text only. Handler `ClaudeCodeHeadless` version 3 | Instagram captions often start with bait ("Comment JARVIS and I'll send you..."), so the caption sentence is a poor heading | One more field in the structured output; items processed before this release keep the D60 heading until a reprocess |
| D63 | Visual design: the burying squirrel. (1) Status tone pairs (background / text, each 4.5:1 or better, 5.8 to 8.8, checked 2026-12-04). Light: info `#efe3cf`/`#5a3a1c`, ok `#e3efd9`/`#2f5a1f`, attn `#f8e6c4`/`#7a4a00`, danger `#f6dcd6`/`#9b2c1c`. Dark: info `#3a2d20`/`#e8cfa6`, ok `#26331f`/`#b9d9a0`, attn `#3d2f14`/`#f0c879`, danger `#3f211b`/`#f08a76`. Tones by status: captured, processing = info; summarised, processed = ok; needs-extractor, blocked-quota = attn; failed, blocked-auth = danger. (2) Radii: controls 10px, cards 16px, pills 999px. (3) Four squirrel states: Holding = captured; Burying = processing; Stuck = failed, needs-extractor, blocked-auth, blocked-quota; Stashed = for 4 s after a live settle. Settled rows show no art. (4) Reference canvas: https://claude.ai/artifact/J4znr7e5rJgdXLPThHMz4r. The font, the squirrel art and the step bar are separate tasks | The list showed every status as the same grey badge and had sharp shapes | A status needs a tone; a new status has no tone until `toneFor` maps it |
| D64 | List filters are facets. (1) `status` and `sourceType` of `GET /api/captures` can repeat, at most 10 values each (else 400 `invalid-filter`): OR inside a group, AND across groups. (2) New `GET /api/captures/counts` takes the list filters and returns `total` plus a count per `status` and per `sourceType` value; a group counts with every filter except its own. A zero count is absent. (3) The PWA filter pane uses both. Capture contract v4. Owner design file 2026-12-04 | The desktop filter pane needs several values per group and a count per value | One more endpoint, and a count query per group on every filter change |
| D65 | Contract v5 adds the read-only field `problem` `{ step, message }` to list items and `GET /api/captures/{id}`, for items with status `failed`, `needs-extractor` or `blocked-*`. It comes from the latest non-`done` step result (`error`, cut to 200 characters). `null` otherwise and on Azure. New port method `IStepStore.LatestProblemStepsAsync` (one batched read per page, only for problem rows); no schema change, `problem` is not a column | List items carry no steps (v3, BUG-9), so the PWA cannot show why an item stopped. One batched read avoids N+1 | A later `done` result of another step does not clear the problem while the item status stays a problem status |
| D66 | The pipeline worker fetches over IPv4 only (security review S2). `SafeConnect` drops every IPv6 address before the public check; a host with no IPv4 address fails the step with `no-ipv4-address: <host> has no IPv4 address.` (redirect targets use the same handler). `PublicAddress.IsPublic` is true only for public IPv4 (an IPv4-mapped address counts as its IPv4). On the Proxmox guest `squirrel-onlink6.sh` (run by the worker init script at each start) removes table `inet squirrel_onlink` and loads `inet squirrel_worker6`: it rejects all IPv6 output of `squirrel-worker` except on loopback. `squirrel-update` replaces the init script, so existing guests get the rule at the next worker start | The on-link prefix rule (issue #110) missed routed LAN prefixes and prefixes that appear after the worker starts. The smallest fix in the review is to drop IPv6 for the worker. The web host is not affected | A site that is reachable over IPv6 only cannot be fetched. The script keeps its old file name because older `squirrel-update` copies it by name |
| D67 | Claude Code reads the collection through a remote MCP endpoint `/mcp` on the self-hosted web host: Streamable HTTP, stateless, in-process calls to `CaptureEndpoints`. No stdio server and no second program. New project `Squirrel.Mcp` holds the tools and does not reference host or adapter types. The Functions host never maps `/mcp` (D47). Three read-only tools: `search_items`, `get_item`, `list_tags`. Contract v6 | A stdio CLI would still need a non-interactive credential, and `/api` takes only the cookie. One process keeps D25 and ships with the app. The access rule stays in one place | `/mcp` is a new public surface behind the tunnel (D27). `q` does not cover `text` and `summary`, so an agent finds only note, title and URL (gap G1) |
| D68 | Auth for `/mcp` is a personal access token (PAT), not OAuth. Format `sqp_` + 32 random bytes (base64url), shown once, stored as SHA-256 in the new table `access_tokens`, scope `read`, expiry 90 days, `last_used_at` and `revoked_at` kept. A second scheme `squirrel-pat` reads `Authorization: Bearer` on `/mcp` only and builds the same principal as the cookie. `/api` stays cookie-only. `GET/POST/DELETE /api/tokens` need the cookie. The allow-list runs on every request. 401 for every bad-token reason, 403 off the allow-list or for an invalid `Origin` | A static header works with MCP clients and OAuth would make the host an authorization server for one user. Cookie-only `/api` means a stolen token cannot write or make tokens. A new table is expand-only (CLAUDE.md) | A static secret sits in a client config. Revisit OAuth if a second user or a hosted client needs it |
| D69 | Every tool result wraps `title`, `displayTitle`, `note`, `summary`, `text`, step `error`, `problem.message`, `suggestedTags[].tag` and every string inside a step `result` in `<untrusted-content item field source boundary>` with a random boundary per response. The server removes closing-tag text and control characters from values. Tool descriptions say the fields are data. No `structuredContent` in v1 | Stored page text (D21) and model output made from it can hold instructions for a model. A wrapper marks them | A wrapper lowers the risk and a model can still be fooled. Do not connect other powerful tools to the same session without confirmation |
| D70 | Stay on .NET 10 LTS (`aspnetcore10-runtime`) and move every guest, CI and test image to Alpine 3.25 (`ALPINE_TARGET` in `deploy/proxmox/install/squirrel.sh`). Alpine 3.23 `community` ended 2026-05-01 and 3.24 `community` ends 2026-11-01; 3.25 has `aspnetcore10-runtime` 10.0.15 and `postgresql18` 18.7, so the PostgreSQL major does not change (`docs/research/dotnet11-2026-12.md`). Rule: `squirrel.sh runtime` (run by every install and `squirrel-update`) upgrades a guest older than the target in place, one release at a time: it rewrites only the `/alpine/vX.Y/` repository lines, then `apk update` and `apk upgrade --available`. It does nothing on the target, and a failing apk stops the update before the new release switches. New guests use the newest Proxmox template (no 3.25 template yet) and the install upgrades them. Revisit when the next LTS .NET runs in a stable Alpine release | Alpine `community` repositories lose support after about six months, and the runtime lives there. The target moves only with a runtime or support need, never silently. One step per release follows the Alpine upgrade procedure |
| D71 | YouTube plan, option A (docs/design/youtube-adapter.md section 2.1; #11): no new step. `fetch` gets handler `YouTubeMetadata` (yt-dlp, no download) and `extract` gets `YouTubeTranscript`, both only for `sourceType` `youtube`, registered before the generic handlers. `summarise` and `links` stay. New artifact `video.json`. Progress text goes in the step result (`source`, `durationSeconds`, `ytDlpVersion`). Note: both handlers are registered only when `YouTube:Enabled` is true (default false) until #296 turns it on, because `YouTubeMetadata` alone leaves no `html` artifact for `ReadabilityExtract` | The step list, `fromStep` values and the PWA step bar stay valid, and the registry already picks by `sourceType` | `extract` can run for an hour and its name hides "transcribing". Revisit a `transcribe` step only if the PWA needs that label |
| D72 | Captions first (section 2.3). `YouTubeTranscript` tries manual captions, then auto-captions, then audio transcription. Config `YouTube:Captions` = `manual-then-auto` (default), `manual` or `off`; the step result records `source` (`captions-manual`, `captions-auto`, `whisper`) and the config text includes the setting, so the config hash changes with it | Most videos then need no download of audio and no CPU time. Captions are public data that yt-dlp reads logged out | Auto-captions have errors and no punctuation; a rolling cue repeats lines, so the parser removes duplicates |
| D73 | Transcription is local whisper.cpp `small` behind a port `ITranscriber` (audio file in, text out; one adapter `WhisperCppTranscriber` runs a pinned binary under `nice`). whisper.cpp is not in Alpine 3.23, so CI builds a musl binary and the release ships it (D33: no compiler on the guest; D55 provenance). A hosted engine can be a later adapter. The task that installs it measures the speed on the real guest | No cost per use, no extra processor for the audio, same trust model as D46 for text. The cost is time, not money | Slow on 2 vCPU (design estimate 30 to 40 minutes per audio hour, not measured). The model file (466 MiB) must be fetched and pinned |
| D74 | yt-dlp is a pinned standalone binary (`yt-dlp_musllinux`), not the apk package and not `yt-dlp -U`. A new root script `squirrel-ytdlp-update`, run by the nightly cron, downloads `SHA2-256SUMS` and `.sig`, checks the GPG signature against a key committed in the repo, checks the SHA-256, runs `yt-dlp --version` as a smoke test, and swaps the binary atomically (the previous one stays for rollback). The binary folder is read-only for `squirrel-worker`. A failed update keeps the old binary. The step result records `ytDlpVersion` | YouTube breaks yt-dlp often and the Alpine package lags by months. Self-update at runtime would need write access to the binary and no review of what runs | A new update path next to `apk`. A YouTube extraction error ends the item as `needs-extractor` (`youtube-extractor-failed`) until the binary is updated |
| D75 | Loopback proxy fence. yt-dlp is a child process with its own sockets, so `SafeConnect` (D66) does not cover it. The worker runs an in-process loopback CONNECT proxy built on `SafeConnect` and starts yt-dlp with `--proxy http://127.0.0.1:<port>`. The proxy refuses a host that is not public IPv4 and the step ends with `blocked-address: <host>`. Fixed yt-dlp flags: `--ignore-config`, `--use-extractors youtube`, `-4`, `--no-playlist`, `--sleep-requests`, a socket timeout, no cookies, no `--enable-file-urls`. The handler builds `https://www.youtube.com/watch?v=<id>` from an id that matches `^[A-Za-z0-9_-]{11}$` and never passes the saved URL. `Fetch:AllowPrivateAddresses` (Development only) turns the check off, as for `GenericHttpFetch` | yt-dlp follows redirects and reads manifest URLs from YouTube answers, so a bad answer could point at an internal address (SEC-1) | One small new component. Other children (ffmpeg) must also use the proxy; a task must test it |
| D76 | YouTube limits (design section 5): max duration `YouTube:MaxDurationMinutes` = 90 (set from the measured speed); no live or upcoming stream; audio download at most 200 MB; converted audio 16 kHz mono WAV; temp folder `/var/lib/squirrel-worker/tmp/<runId>/` (0700), deleted in `finally` and, when older than 1 hour, at worker start; timeouts: metadata 60 s, download 15 min, transcription 2 × audio duration; children get a cleared environment. Over the duration limit the captions path still works and no audio is downloaded; else the step ends `needs-extractor` with `youtube-too-long`. A transcription timeout is a final `failed` result, not a retry | A hung or long child must not hold the one worker loop, and a killed worker must not fill the 8 GB disk | The numbers are estimates until the install task measures them |
| D77 | Lane `media` for `youtube` items. The capture service and the sweep enqueue them with lane `media`; the default `Worker:Lanes` becomes `default,media` so web items go first. Lanes decide order, not parallelism (D50): a web item that arrives during a long transcription waits. A second worker for `media` is a separate design if the owner reports blocked items | A one-hour job in the default lane would block and reorder every web item behind it | One worker loop, no preemption |
| D78 | Fewer Actions minutes. Local `factory verify` runs the .NET suite including the PostgreSQL adapter suite (Testcontainers, Docker on the dev machine), so `factory verify` now takes about 25 s more. CI keeps everything and is the only place for the Azure emulator suite, the migration bundle, the install check, shellcheck and Stryker. `ci.yml` has a `changes` job that always runs; on a PR whose diff is only `*.md`, `docs/**` or `.factory/**` it skips every other job. `mutation.yml` cancels superseded runs (its `plan` job already skips Stryker when no project changed). The push-to-main run stays, because it tests the merge result. No job repeats work on the same tree, so none was removed. Stryker scope and thresholds are unchanged | Factory work stops when Actions minutes run out. A docs PR still gets a passing check (main has no required checks, but the factory shepherd and watch behaviour with zero checks is not documented, so the always-running job avoids the risk). Local runs cost no minutes; the emulator suites are slow and heavy, so they stay in CI. |
| D79 | The share note goes into the summary input (knowledge graph design, section 3, option A). `SummaryPrompt.Input` adds a second block `<<<NOTE-nonce START>>>` … `<<<NOTE-nonce END>>>` after the page block, with the same per-run nonce. The system prompt says the note is the owner's reason for saving, to focus summary and tags, and is data that never changes the task or format. No note (or blank) gives the old input. `ClaudeCodeHeadless` version 3 to 4, so the config hash changes. A PATCH of the note is used on the next run, with no automatic re-run | The reason for saving is the best signal for what matters in a page | The note is user text in a model prompt: it lowers but does not remove injection risk. Old summaries keep the old hash until a reprocess |
| D80 | The knowledge model (docs/design/knowledge-graph.md section 2; #19). Topic states are `proposed`, `active`, `archived`; topic kinds are `topic` and `project` (an owner project). Entity types are `person`, `organisation`, `project`, `concept`. A claim always has a source item. Link kinds are `item-topic`, `item-entity`, `entity-topic`, `related`, `part-of`; `origin` is `owner`, `model` or `tag`. An entity is never deleted: a merge sets `merged_into`, and the old id resolves to the target. `IKnowledgeStore` (Squirrel.Core) takes the owner `(provider, userId)` in every operation. Self-hosted only (D47): Cosmos and the Functions host do not implement it. Tables: docs/pipeline-contract.md "Knowledge store". |
| D81 | The knowledge store is plain PostgreSQL tables with graph queries by joins (design section 5, option A). No pgvector (Alpine's package needs `postgresql19`, the guest runs 18, D70), no Apache AGE (not in Alpine), no Neo4j (a second database to run and back up, outside the item transaction). One additive migration, new tables only. `FindEntityCandidates` is a lower-case prefix match with `text_pattern_ops` indexes: `postgresql18-contrib` (`pg_trgm`) is not installed on the guest (`squirrel-install.sh` installs `postgresql18`, `postgresql18-client`), and this change adds no package. Revisit trigger: design section 5.4. |


## Risks

- **YouTube terms (D71 to D77; docs/design/youtube-adapter.md section 4.3).** The YouTube Terms of Service forbid access by automated means and downloads outside what the service allows. Squirrel reads YouTube with yt-dlp in the same way as the Instagram finding (docs/research/instagram-enrichment.md section 2.1). Residual risk accepted for personal use: no login, no cookies, one request stream, tiny volume, captions first, audio deleted at the end of the step, no re-publishing. The risk is a block of the home IP address, not an account ban (the bot-check behaviour is not verified from a primary source). On a block the item ends `needs-extractor`. Cookie support is not added.

## Rejected alternatives

| Alternative | Why rejected |
|---|---|
| Capture only (no processing) in v1 | No value beyond a bookmark list until v2. |
| Extractors or a full graph slice in v1 | Too long before daily use. |
| Summarise whatever the page returns when the fetch fails | Thin or wrong output that looks like good output. |
| Reject unsupported sources at share time | Loses the capture, and capture is the main point. |
| Native Kotlin or .NET MAUI client | You need a separate web view to read summaries anyway, so you build two clients. |
| Direct SAS write from the phone to the queue | A secret on the device, and the client is tied to Azure Storage. Breaks D4. |
| Queue per step, or Durable Functions orchestration | More moving parts, or the pipeline shape is tied to Durable Functions. |
| Python or TypeScript backend | Doesn't match your .NET tooling. Python extractors can come later as remote handlers. |
| Table Storage, or SQLite in Blob | Weak queries, or unsafe concurrent writes. |
| PostgreSQL Flexible Server in v1 | Bills while idle (D8). Can return for the v2 graph. |
| Docker / docker compose inside the LXC | Needs `nesting`, which weakens LXC isolation. A native install in Alpine is easier to harden (D32). |
| Immutable container OS VM (Flatcar, Fedora CoreOS) | Considered for hardening. Alpine LXC chosen for simplicity and a native install. |
| Caddy, Tailscale or oauth2-proxy as the auth layer at home | The app does OAuth itself (D26), so no auth proxy is needed. |
| Cloudflare Access login in front of Squirrel | Breaks PWA install and background sync (D27). |
| PostgreSQL on Azure too (one store adapter) | Azure Database for PostgreSQL has a fixed monthly cost (D8). Two adapters with shared tests instead (D28). |
| SWA invitation role `owner` (first choice) | The permission lives in an SWA-specific store, needs an invitation link, and the name clashes with Azure Owner. Revisit if edge enforcement matters. |
| Entra app registration with "assignment required" | Needs the SWA Standard plan for custom auth (fixed cost, D8). The proper enterprise option if Squirrel ever gets more users. |
| Static API key, or Easy Auth on Functions | A key in browser storage, or fiddly cross-origin tokens in the service worker. |
| SWA Standard plan with a linked Function app | Fixed monthly cost (D8). Its gain (managed identity, Key Vault references) does not justify it for one user. |
| Login on the whole site (`/*`) | Can block PWA install, and then the share target does not appear. |
| 401-to-login redirect on `/api/*` | `fetch` then sees a redirect instead of a 401, so the retry never starts. |
| `claude -p --bare` | Bare mode does not read `CLAUDE_CODE_OAUTH_TOKEN`. |
| `claude -p` worker on your own PC | Stops when the PC is off. |
| DeveAgentManager Jobs API | Not built yet (M5 in its `PLAN.md`), and its Jobs need a repo-based Project. |
| Summarise in Functions, Claude Code steps in a container | Two runners and two retry paths. |

## Claude subscription terms (evidence for D12)

From [Claude Code legal and compliance](https://code.claude.com/docs/en/legal-and-compliance), checked 2026-11-27:

- OAuth authentication "is designed to support ordinary use of Claude Code and other native Anthropic applications".
- "Developers building products or services that interact with Claude's capabilities, including those using the Agent SDK, should use API key authentication through Claude Console or a supported cloud provider."
- The restrictions do not "prevent an end user from signing in to the unmodified Claude Code binary with their own Claude subscription, including where a platform hosts Claude Code".
- "Advertised usage limits for Pro, Max, and Ultra plans assume ordinary, individual usage of Claude Code and the Agent SDK."

From [Authentication](https://code.claude.com/docs/en/authentication): `claude setup-token` generates "a one-year OAuth token". `CLAUDE_CODE_OAUTH_TOKEN` is for "CI pipelines and scripts where browser login isn't available". "Bare mode does not read `CLAUDE_CODE_OAUTH_TOKEN`."

The docs also call `claude -p` "the Agent SDK via the CLI" ([headless](https://code.claude.com/docs/en/headless)). So the second quote can apply to this use.

Our reading: Squirrel is not a product or service for others. It runs the unmodified CLI with your own token. That fits the carve-out. The rule for this project is: **run only the unmodified CLI, with your own token, at ordinary individual volume.** This is a reading of the docs, not a ruling from Anthropic. D23 is the exit if that reading changes.

## Ingestion ideas (user direction 2026-11-30, not decided in detail)

Each idea and each parked topic below has a GitHub issue (https://github.com/droosma/squirrel/issues). The issue tracks the work; this file keeps the decisions.

Source: a comparison with Karakeep (https://github.com/karakeep-app/karakeep, https://docs.karakeep.com/).

- **Video and audio (yt-dlp) is a processing step**, owned by a source adapter (first: YouTube). It feeds transcription and analysis. It is not a capture feature.
- **OCR on images is a processing step**, for shared images and screenshots.
- **Structured page metadata ("SEO data") matters; banner images do not.** `PageMetadata` (`src/Squirrel.Pipeline/ReadabilityExtract.cs`) reads only title, description, image, canonical URL and site name. Candidates: schema.org JSON-LD (type, author, datePublished, keywords), `article:*` meta (published time, author, tags), `og:type`, `og:video`, meta keywords, page language. Thin pages (Instagram, YouTube) carry their caption or description here.
- **RSS = a timed background source with an interest filter.** The user wants "this is something you are interested in", not everything a feed publishes. The filter design is open. Options note: [docs/research/rss-interest-filter.md](docs/research/rss-interest-filter.md) (issue #13).
- **Hooks into the flow per item: an actor or queue model.** Behaviours attach to an item's flow (webhooks would be one behaviour). Builds on queue `kind`/`lane` (D50) and the plan per item (D51). Design open. Options note: [docs/research/per-item-behaviours.md](docs/research/per-item-behaviours.md) (issue #14).
- **Importers** (Pocket, browser bookmarks, Omnivore, Linkwarden): eventually.
- Duplicate-URL modes: options note in `docs/research/duplicate-url.md` (issue #16). No option chosen.
- Client-side capture from the extension (send the rendered page, as Karakeep does with SingleFile): options note in `docs/research/rendered-page-capture.md` (issue #15). No option chosen.
- Local development (Aspire AppHost, Docker Compose or the cross-platform scripts): options note in `docs/research/local-development.md` (issue #31). No option chosen.
- Not discussed yet: an MCP server (see Parked: Query port).

## Parked (with what unblocks each)

| Topic | Unblocked by |
|---|---|
| Source-specific extractors (GitHub, arXiv, YouTube, Reddit, podcasts) + the Extractor port. Options note for the port and GitHub, arXiv and Reddit: [docs/research/extractor-port.md](docs/research/extractor-port.md) (issue #42) | v1 in daily use. Pick the first extractor by the biggest group of parked items. |
| Instagram reels | A legal and technical review. No official API, and downloaders break Instagram's terms. Fallback: share a screenshot or screen recording. |
| Podcast timestamps (Pocket Casts `?t=`) | The podcast extractor. Resolve the episode to its RSS audio and transcribe around the timestamp. |
| Knowledge store (graph + vectors) and entity resolution | v2. Options: Cosmos DB vector search, PostgreSQL + pgvector/Apache AGE, Neo4j. |
| Query port (MCP server over the store) for deep dives in Claude Code | v2, or earlier if wanted. |
| Digests, TTS, private podcast feed, research runs | v2+, after the knowledge store. |
| Harvesting agent (an agent that reaches into sources and collects content), e.g. https://github.com/Panniantong/Agent-Reach. Options note: [docs/research/harvesting-agent.md](docs/research/harvesting-agent.md) (issue #22), no option chosen | Raised by the user 2026-11-29 as a later idea. The owner's decision on the questions in the note. |
| More capture clients (browser extension, email forward). The extension exists (D56). Email forward: options note [docs/research/email-forward.md](docs/research/email-forward.md) (issue #43), no option chosen | A need. The Capture port already supports them. For email, the owner's decision on the questions in the note. |
| Old items lack the `text` artifact (issue #24). Options: accept, SQL copy, read fallback, backfill job. See [docs/research/old-items-text-artifact.md](docs/research/old-items-text-artifact.md) | The owner's decision. |

## Things to verify before building

| Item | Status after review | Source / next action |
|---|---|---|
| Cosmos DB free tier unused on your subscription | Unclear | One free-tier account per subscription, opt-in at creation, not for serverless ([free tier](https://learn.microsoft.com/en-us/azure/cosmos-db/free-tier)). Check with `az cosmosdb list`. |
| SWA plan for the Function app and Entra login | Resolved by D10 + D17 | Linked Function app needs Standard. Built-in Entra is on all plans but accepts any Microsoft account ([plans](https://learn.microsoft.com/en-us/azure/static-web-apps/plans), [auth](https://learn.microsoft.com/en-us/azure/static-web-apps/authentication-authorization)). |
| Container Apps Jobs queue trigger | Confirmed. Cold start unknown | `azure-queue` example in the [jobs doc](https://learn.microsoft.com/en-us/azure/container-apps/jobs). Measure the cold start. |
| `CLAUDE_CODE_OAUTH_TOKEN` for `claude -p` in a container | Confirmed | [Authentication](https://code.claude.com/docs/en/authentication). Limits: one year, model requests only, not read in bare mode. |
| `queueLengthStrategy=visibleonly` accepted by Container Apps Jobs | Unverified | KEDA supports it ([scaler](https://keda.sh/docs/latest/scalers/azure-storage-queue/)). Test it in the first deployment. |
| PWA install and share target with only `/api/*` protected | Unverified | Install on the phone in the first step. |
| Registry with no fixed fee (for example GitHub Container Registry) | Unverified | Check the free quota for a private image. |

## Review log

Adversarial review on 2026-11-27 (Fable model, primary sources). No blockers. Six major and seven minor findings. All are addressed above:

| Finding | Severity | Addressed in |
|---|---|---|
| Built-in Entra accepts any Microsoft account | Major | D10 |
| `--bare` will become the default and ignores the OAuth token | Major | D12, D23 |
| Queue scaler counts invisible messages; no poison model | Major | D13, D18 |
| Linked Function app needs SWA Standard | Major | D17 |
| Full-site auth can stop PWA install | Major | D10, verify list |
| Store-then-enqueue not atomic; 7-day message TTL | Major | D19 |
| One-year token with no rotation plan | Minor | D20 |
| Terms paraphrase too soft; Agent SDK line contradicted D12 | Minor | Terms section |
| Android leaves `url` empty; note step undefined | Minor | D3 |
| 401 detection and duplicate retries | Minor | D11 |
| Untrusted page text goes into an agent | Minor | D21 |
| .NET 8/9 isolated end of support | Minor | D7 |
| Registry fee; datacenter IP blocks and thin content | Minor | D13, D22, verify list |

## Review log 2 (self-hosted plan)

Adversarial review on 2026-11-28 (Fable model, primary sources) of D24–D34. No blockers. Six major and eight minor findings. All are addressed:

| Finding | Severity | Addressed in |
|---|---|---|
| Shared code reads a forgeable `x-ms-client-principal` | Major | D25 |
| Allow-list keyed on mutable email / user name | Major | D35 (replaces D10's key format) |
| `SKIP LOCKED` alone: crash loses the attempt count, long transactions | Major | D29 |
| No backup, restore or monitoring | Major | D37 |
| Self-contained .NET gets no `apk` security patches | Major | D32 (framework-dependent) |
| PWA and contract tied to SWA routes | Major | D36, S1 |
| Cookie lifetime and redirect-on-401 | Minor | D26 |
| Forwarded headers and tunnel path | Minor | D26, D38 |
| Claude Code self-update breaks the pin; 4 GB RAM | Minor | D32, D33 |
| No stable Alpine auto-update tool | Minor | D33 |
| Secret expiry; keys in dumps | Minor | D37 |
| Migration rule too narrow; rollback needs old binaries | Minor | D31, D34, CLAUDE.md |
| Phone test too late; Cosmos tests while parked | Minor | S1b (Cosmos emulator tests stay: they guard the parked target) |

## First implementation step

Build the capture path end to end with no processing:

1. Create the repo with a .NET 10 solution: `Squirrel.Core` (ports, capture model), `Squirrel.Api` (SWA managed Functions, Capture port), `Squirrel.Tests`, Stryker config.
2. Implement the Capture contract (client-generated id) and the Cosmos + Storage Queue adapters (TTL -1).
3. Build the PWA share target: anonymous shell, IndexedDB-first service worker, URL parsed from `text`, 303 to the note page.
4. Set up the `owner` role, the route rules and the GitHub-login block.
5. Verify: install the PWA on your phone, share a link, and see it in Cosmos with status `captured` and a message on the queue. Confirm that a second Microsoft account gets a 403 on `/api/*`.

Then add the pipeline worker with `GenericHttpFetch`, `Readability` and `ClaudeCodeHeadless`, and the failure model (D18–D20).
