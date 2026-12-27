# Squirrel: progress

Goal of this run: DESIGN.md "First implementation step" (capture path end to end, no processing).
Read DESIGN.md and docs/capture-contract.md first.

## Phases

| # | Phase | Owner | Status | Verify |
|---|---|---|---|---|
| P0 | Design + contract | main | done | DESIGN.md, docs/capture-contract.md exist |
| P1 | Repo skeleton: git init, .NET 10 solution, CI + mutation workflows, Stryker | backend agent | done | `dotnet build` 0 warnings; `dotnet test` green; Stryker baseline Core 100%, Api 51.67% |
| P2 | Capture port: Core (contract, URL resolution, source type, ports), Cosmos + Queue adapters, HTTP Functions with role check | backend agent | done | 145 Core + 22 Api tests pass; `func start` maps both routes; 401/403/400 checked with curl |
| P3 | PWA: manifest, share target, IndexedDB-first service worker, note page, list page, staticwebapp.config.json | PWA agent | done | `node --test` passes (24/24); headless Edge E2E against a mock API passes (30/30) |
| P4 | Local end-to-end check (Azurite for the queue; Cosmos emulator if it runs on this machine) | main | done | Through SWA CLI :4280 on Cosmos vNext emulator + Azurite: 401 anon, 401 no role, 201 + doc + plain-JSON message, 200 on retry (no 2nd message), filters, 201 with Azurite down, Edge share E2E 6/6. Paging not verifiable on the emulator |
| P5 | Azure: resource group, SWA Free, Cosmos, Storage, GitHub repo + deploy, API allow-list (option B, replaces owner invite) | main | **parked** (2026-11-28: Azure target parked, D24; deploy failed on Cosmos region capacity; deploy workflow is manual-only). 2026-11-29: resource group `rg-squirrel-prod` deleted; Azure is a capture-only target (D47) | phone share lands in Cosmos + queue; account not on the allow-list gets 403 |
| R1 | Adversarial review of the self-hosted plan (DESIGN D24–D34) | Fable agent | done (no blockers; 6 major + 8 minor folded in as D25–D38, DESIGN "Review log 2") | findings folded into DESIGN.md |
| S1 | `Squirrel.Api.Web` ASP.NET Core host, shared endpoint code, OAuth login (Microsoft + GitHub), allow-list, Data Protection keys, forwarded headers | agent | done (2026-11-28) | 175 Core + 26 Adapters + 23 Api + 62 Web tests pass, 0 warnings; local curl with fake login: 401 anon, 201, 200 duplicate, list, 403 other user, `/.auth/me`, PWA at `/` |
| S1b | Early real-path test: web host behind the user's nginx + Cloudflare hostname, PWA install + login + share on the phone | main + user | deferred to S4 (2026-11-28: user chose local emulation first) | phone share accepted through the public hostname |
| S2 (history: Alpine, superseded by D87) | Postgres store + queue adapters (EF Core), migration bundle in CI, shared adapter tests (Postgres + Cosmos emulator) | agent | done (2026-11-28) | shared suite passes on InMemory, Postgres, Cosmos emulator (2 paging cases skipped) and Azurite; 176 Core + 23 Api + 65 Web + 65 Adapters (2 skipped) tests, 0 warnings; bundle runs on alpine:3.23; local curl on Postgres: 201, 200, paging, filters, 400 bad token, login and data survive a restart |
| S3 (history: Alpine, superseded by D87) | Proxmox one-liner: Alpine LXC, native install, hardening (D33), config prompts, update mode | agent | done in emulation (2026-11-29): branch `parked/s3-installer` merged into `main`; INST-1 to INST-4 fixed (D54); `deploy/test/test-install.sh` 71/71 checks. Not run on real Proxmox yet (S4); `ct/squirrel.sh` checked with shellcheck and `--dry-run` only | install + update run on a test LXC |
| S4 | Deploy to the user's Proxmox, nginx + Cloudflare routes, phone test | main + user | parked (production deployment, later) | phone share lands in Postgres via the public hostname |
| C0 | Capture UX research (tags, categories, suggestions, desktop capture) | research agent | done: `docs/research/capture-ux.md` | options agreed with the user |
| C1 | Capture polish: note + tags with suggestions, edit later, list search/manage, desktop capture | backend agent + frontend agent | backend done (2026-11-29, contract v2: tags, PATCH, DELETE, search filters, GET /api/tags); frontend done (2026-11-29: note page tag chips, list search/tag/untagged/archive/edit/delete, MV3 extension; 50 web + 15 extension unit tests, 12 PWA E2E + 2 extension smoke tests in headless Edge against a mock API) | tag a share in two taps; find it by search or tag |
| F1 | Pipeline worker on this PC: fetch → extract → Claude Code summary | agent | done (2026-11-29): `Squirrel.Worker` + `Squirrel.Pipeline` (GenericHttpFetch, Readability, ClaudeCodeHeadless v1), content store, reprocess endpoint, migration `PipelineV1`. UI for reprocess and step details: later round | local run on Postgres: GitHub, arXiv and BBC summarised; Instagram, Reddit and YouTube `needs-extractor`; reprocess `fromStep` summarise reruns only the summary |
| A1 | Review fixes: SEC-1..10, BUG-1..9, TEST-1, ARCH-1..5, REL-1..4, INST-1..4 (docs/reviews/2026-11-29-review-backlog.md) | agents | done (2026-11-29), only UPG-1 (.NET 11) open. Flaky update check: root cause fixed in the product (D53; Firefox 161 checked 2026-12-02: not late, Safari still untested, #25) | CI green on `4bed9d5`; later commits checked locally (Actions minutes used up) |
| G1 | Go public: full local check, squash history to one commit, secret scan (gitleaks + trufflehog, all refs, Actions logs, author e-mail), user's final yes, switch to public, enable secret scanning + push protection | main | public-ready (2026-11-30): full local check passed (build 0 warnings; .NET tests; web 78 + E2E 16; extension 16; install check 13/13; shellcheck 0.9.0 clean; test-install 71/71; Azure emulator suite 45 pass + 2 accepted skips; Api.Web Stryker 76.56% vs break 70). Secret scan clean (gitleaks, trufflehog, greps, GitHub settings and logs). History squashed to one commit (option A). Waiting for the user to switch to public | scan report shown to the user; repo public |

## Backlog

The backlog lives in GitHub issues: https://github.com/droosma/squirrel/issues (board: https://github.com/users/droosma/projects/1). Phases below are history; new work starts as an issue.

## Rules for this run

- The user approved the first commit and push (2026-11-27). First commit 3a986c5 is on `main` in the private repo https://github.com/droosma/squirrel. CI (build and test) passed.
- Azure (P5) was approved on 2026-11-27 and is now parked (D24). Do not change Azure resources until the user picks Azure up again.
- LF line endings. No secrets in files.

## Phone test (2026-11-27)

Passed. PWA installed on Android through an anonymous dev tunnel (`devtunnel host -p 4280 --protocol http --allow-anonymous`).
An authenticated tunnel fails: Chrome fetches the manifest without the tunnel cookie and gets a 302 ("this app cannot be installed").
A shared Instagram reel with a note arrived in Cosmos (`client` pwa/1, `sourceType` instagram, `status` captured) and on the queue.

## Resume notes

- Toolchain checked 2026-11-27: .NET SDK 10.0.404 and 11.0.100 present, Node v27, git, az 2.93, gh logged in.
  Azure Functions Core Tools was not installed (first-time setup started on win-arm64). SWA CLI not installed.
- P3 (2026-11-27): PWA in `web/` (no build step). Tests: `cd web && npm test`. Icons: `node tools/make-icons.mjs`.
  Synced records are deleted from IndexedDB on 200/201. Every sync promotes `pending-note` records older than 10 min.
  Follow-ups done (summary field, tokenizing test, promotion): 24/24 unit, 30/30 E2E.
  Open: confirm `apiRuntime` with the backend agent. Real Android share untested.
- P1/P2 (2026-11-27): `apiRuntime` `dotnet-isolated:10.0` is correct
  (https://learn.microsoft.com/en-us/azure/static-web-apps/languages-runtimes, no end-of-support date listed).
  Build and test: `dotnet build Squirrel.slnx`, `dotnet test Squirrel.slnx`. Stryker: `dotnet tool restore`, then `dotnet stryker` in a test project folder.
  Thresholds (high/low/break): Core 100/98/95, Api 80/60/50. Api gaps: `Program.cs` and the Cosmos calls have no unit tests (P4 covers them).
  Local host: the npm `func` (win-arm64) did not finish its first-time setup. This works:
  `%LOCALAPPDATA%\AzureFunctionsTools\Releases\4.131.0\cli_x64\func.exe start` in `src/Squirrel.Api`,
  after `cp local.settings.json.example local.settings.json` and a base64 Cosmos key (a non-base64 key makes every request 500).
  P4 needs: create the `captures` queue in Azurite and the `squirrel`/`items` container (partition key `/id`). The adapters do not create them.
- P4 (2026-11-27): run locally with `scripts/setup-local.ps1`, `scripts/run-local.ps1`, `scripts/stop-local.ps1 [-Remove]` (see README.md).
  SWA CLI 2.1.0 is a dev dependency in `scripts/`. The Cosmos vNext emulator runs with `--protocol https` and supports only gateway mode.
  Fix: new setting `Cosmos__ConnectionMode` (default Direct, `Gateway` in the example), plus 6 tests. 153 Core + 28 Api tests pass.
  Emulator limit: ORDER BY queries ignore `pageSize` and return no continuation token, so check paging on real Cosmos in P5.
  Open: an invalid `continuationToken` returns 500 (contract does not define it). An enqueue failure makes POST take about 36 s (SDK retries).
  P5 checks (SWA CLI may differ from real SWA): status for a login without `owner` (CLI: 401), POST `/share-target` without the
  service worker (CLI: 405, not the 302 rule), role assignment by invite instead of the CLI login form.
- P5 (2026-11-27, paused): `infra/main.bicep`, `infra/bootstrap.ps1`, `.github/workflows/deploy.yml` (after ci on main, OIDC, what-if, deploy, `dotnet publish` + SWA deploy).
  Bootstrap ran: `rg-squirrel-prod`, a user-assigned identity, Contributor on the group only, env `production` with AZURE_* variables.
  GitHub sends an immutable OIDC subject (owner and repository ids, not names); bootstrap reads its prefix from the API.
  The deploy run failed: Cosmos DB refuses West Europe and North Europe
  for this subscription (`az cosmosdb locations list`: isSubscriptionRegionAccessAllowedForRegular false). Germany West Central, France Central,
  Sweden Central, UK South allow it. Bicep now has `cosmosLocation` (default germanywestcentral). SWA, Storage stay in westeurope.
  The failed Cosmos account (westeurope, state Failed, free tier on) was removed with the resource group on 2026-11-29 (see below).
  Option B (allow-list) is done in code: route `authenticated`, `Auth__AllowedUsers` (`provider:userDetails`), Core `AllowList` + tests
  (167 Core + 29 Api pass, 0 warnings), local placeholder `aad:dev@localhost`, `invite-owner.ps1` removed.
  Not done: `deploy.yml` must pass `--parameters allowedUsers="$ALLOWED_USERS"` (env from `vars.SQUIRREL_ALLOWED_USERS`) to what-if and create;
  `bootstrap.ps1` needs a mandatory `-AllowedUsers` parameter that sets `SQUIRREL_ALLOWED_USERS` with `gh variable set --env production`.
  Then: run bootstrap with `-AllowedUsers 'aad:<email>'`, delete the failed Cosmos account, push, watch deploy, run the P5 verify list
  (anonymous GET /, /manifest.webmanifest, /sw.js 200; anonymous POST /api/captures 401; /.auth/login/github 404; Cosmos free tier + 1000 RU/s; SWA Free; cost list).
- Azure removed (2026-11-29, on the user's request): the resource group `rg-squirrel-prod` was deleted with all its resources, the identity and the role assignment.
  The GitHub environment `production`, the deploy run logs, the deployment records and the federated credential were deleted too (REL-1, REL-2).
  Azure is a capture-only target (D47). To use it again: `./infra/bootstrap.ps1 -Subscription <subscription id>`, then the deploy workflow.
  The subscription id is a required parameter and is not in the repository (REL-3).
- S1 (2026-11-28): contract auth section is host-neutral (D35, D36). Identity = `CallerIdentity(provider, userId, displayName)` from the host.
  Allow-list `provider:userId`, exact case-sensitive match (Core `AllowList`). Shared endpoint code = Core `CaptureEndpoints` (returns status + body, no host types).
  Functions host reads only `x-ms-client-principal` (`identityProvider` + `userId`) in `SwaClientPrincipal`. Adapters moved to `src/Squirrel.Adapters`
  (Cosmos, Storage Queue, thread-safe in-memory pair with keyset page tokens). Web host `src/Squirrel.Api.Web`: `Store:Provider` InMemory|Cosmos,
  `Queue:Provider` InMemory|StorageQueue (required), cookie `squirrel.auth` (90 days sliding, HttpOnly, Secure, Lax), 401/403 instead of any redirect
  (cookie events; the .NET 10 release notes name `IApiEndpointMetadata`, not a `DisableCookieRedirect()` method), Microsoft via OIDC `/common`
  (userId `tid:oid`), GitHub via `AspNet.Security.OAuth.GitHub` 10.1.0 (numeric id), callbacks `/signin-oidc` and `/signin-github`,
  dev-only fake login (`Auth:FakeLogin:Enabled`, start fails outside Development), `DataProtection:KeysPath`, `ReverseProxy:KnownProxies`
  (none set = forwarded headers off, because ASP.NET Core trusts every sender when both known lists are empty), `/health`.
  Run: `dotnet run --project src/Squirrel.Api.Web` (http://localhost:5080). OAuth registration steps and config keys: README.
  Stryker baselines: Core 99.26% (break 95), Api 65.62% (break 50), Adapters 86.36% (break 80), Api.Web 74.10% (break 70, `coverage-analysis: all`).
  Api.Web survivors in `Program.cs` startup lines are not activated by Stryker inside the test host. The tests cover that behavior.
  Open: OIDC/GitHub callbacks are not tested against the real providers (S1b). Cosmos/Storage calls have no unit tests (emulator only).
- S2 (2026-11-28): queue port has leases (D29): `ClaimAsync(lease)` returns `QueueJob(Id, Message, Attempts, LeaseToken)` or null;
  `CompleteAsync`, `AbandonAsync(delay)`, `PoisonAsync` return false when the lease is lost. The worker (later) poisons when `Attempts` > its maximum.
  Storage Queue: visibility timeout = lease, dequeue count = attempts, pop receipt = token, poison queue `<QueueName>-poison` (`captures-poison`; create it in Azure too).
  Postgres (`src/Squirrel.Adapters/Postgres`): tables `captures` (timestamptz + `steps` jsonb, indexes on (captured_at, id) and with status / source_type first),
  `queue_jobs` (claim = one UPDATE with `FOR UPDATE SKIP LOCKED`; poison = `poisoned_at` set), `data_protection_keys`. Keyset page token = base64url "capturedAt|id" (InMemory too).
  Invalid page token: 400 `invalid-continuation-token` (contract updated; Cosmos maps the SDK's 400 substatus 20007).
  Shared suite: `CaptureStoreContract`, `ProcessingQueueContract` in `tests/Squirrel.Adapters.Tests`; Testcontainers (one container per service per run).
  `SQUIRREL_TEST_POSTGRES` = server connection string uses a running Postgres instead (mutation workflow). Trait `Backend=AzureEmulators` marks Cosmos/Azurite.
  (History, Alpine era, superseded by D87: CI now builds `linux-x64`.) Migration bundle: framework-dependent `linux-musl-x64` (D32 runtime is on the LXC; about 52 MB). Build with `--target-runtime`, not `--runtime`
  (`--runtime` only changes the build and gives a Windows exe). No Central Package Management here, so dotnet/efcore#37006 does not apply.
  (History.) On Alpine the bundle prints "Cannot load library libgssapi_krb5.so.2" and still works; S3: `apk add krb5-libs` or `Gss Encryption Mode=Disable`.
  Local: `setup-local.ps1` starts `squirrel-postgres` (127.0.0.1:5433, user/password/db `squirrel`) and applies migrations; `dotnet run --project src/Squirrel.Api.Web --launch-profile postgres`.
  Stryker: Adapters 75.00% (break 72; Cosmos/Storage code is emulator-only, so no coverage in Stryker; `SquirrelDbContext.cs` excluded because EF caches the model per process,
  so Stryker cannot activate mutants in `OnModelCreating`; the migration test covers the model), Core 98.56% (break 95). Api.Web not re-measured (the run was stopped for low memory).
- C1 frontend (2026-11-29): `web/lib/tags.js` (contract tag rules, same steps as `TagRules.cs`; suggestions same site → recent → frequent), `tag-editor.js` (chip editor, shared),
  `tag-cache.js` (GET /api/tags in IndexedDB store `kv`, DB version 2; refreshed on page open and after a sync that posted something), `list-api.js` (filters ↔ query, PATCH bodies with changed fields only).
  New shares post `schemaVersion` 2 with `tags`. Pending v1 records post unchanged as v1; a v1 record that the note page saves becomes v2. Shell cache `squirrel-shell-v2`.
  List edits (PATCH/DELETE) need the network: offline the page says so and keeps the input. The contract client note asks for queued offline edits: not built (brief said online-only).
  E2E: `cd web && npm run e2e`, `cd extension && npm run e2e` (headless Edge via CDP, mock API in `web/e2e/mock-api.mjs`, no packages). CI runs only the unit tests.
  Extension: `extension/` (MV3, optional host permission requested in the options page, Alt+Shift+S). `lib/shared/` and `icons/icon-192.png` = copies of web files, not in Git; `npm run sync-shared` makes them (`npm test`, `npm run e2e` and `deploy/build-extension.sh` run it).
  Verified in headless Edge 158: popup `fetch` with `credentials: "include"` sends the `SameSite=Lax; HttpOnly; Secure` cookie, no CORS headers needed, header `Origin: chrome-extension://<id>`. No server change needed.
  `--load-extension` works in Edge 158 (the smoke test also passes `--disable-features=DisableLoadExtensionCommandLineSwitch`). Firefox and Chrome not tested. Login button opens `/.auth/login/aad` only.
- C1-backend (2026-11-29): contract v2 in Core, all stores and both hosts. Core: `TagRules` (normalization, pure), `CapturePatch` (PATCH body + apply; updatedAt moves only on a change),
  `TagStatistics` (GET /api/tags counts and host rule), `CaptureQuery` gets `Terms`, `Tags`, `Untagged`, `Archived` and `Matches` (the in-memory filter).
  Port `ICaptureStore`: `UpdateAsync(id, change)` (atomic read-change-write of note, tags, archivedAt, updatedAt; Postgres `FOR UPDATE`, Cosmos ETag retry),
  `DeleteAsync`, `ListTagsAsync` (all stores read tags, url, updatedAt of tagged items and count in process: the host rule is .NET code; fine for one user).
  Postgres migration `CapturePolish` is expand-only: `tags text[] NOT NULL DEFAULT '{}'` + GIN index (the tag filter translates to `@tags <@ tags`), `archived_at` and `updated_at` nullable timestamptz.
  A null `updated_at` (row of the previous release) and a Cosmos document without the v2 fields read through `CaptureItem.WithV2Defaults`. Search: Postgres `ILIKE` with `\` escape, Cosmos `CONTAINS(..., true)`.
  Reading of the contract: an empty `q`, `untagged` or `archived` value counts as absent (like `status`); an empty `tag` value is `invalid-filter`.
  Tests: 356 Core + 28 Api + 74 Web + 113 Adapters (2 Cosmos paging cases skipped, as before), 0 warnings. Local curl on Postgres (upgrade from Initial with a v1 row) passed.
  Stryker Core 96.11% (break 95) before `CaptureItemTests` covered the 8 `WithV2Defaults` mutants (not re-measured); Adapters and Api.Web not re-measured.
  **Worker (F1) must**: complete (delete) a job whose item does not exist, and must not create an item again (contract v2, DELETE).
- Install check (2026-11-29): Android made only a home-screen shortcut after the move to the web host. Headless Edge 158 found no host or `web/` cause:
  on http://localhost:5080 and through the anonymous tunnel (after its anti-phishing page, also with Android emulation) `Page.getInstallabilityErrors` is empty,
  the service worker activates, all 19 precache files are cached, and the manifest parses with `share_target`. The tunnel adds `Cache-Control: no-cache,no-store` and `nosniff`
  to every response (also to responses that set their own), so the SWA CLI run of 2026-11-27 got the same headers. The tunnel serves its anti-phishing HTML to any request with
  `Accept: text/html` and no tunnel cookie. Next step on the phone: remote debugging (`chrome://inspect`) and `chrome://webapks`.
  New check against the real host: `dotnet build src/Squirrel.Api.Web`, then `cd web && npm run check:install` (CI job "install check"). **Run it after every change to the host or `web/`.**
  Tag editor (PWA + extension): an "i" button (`aria-expanded`) shows the tag help text.
- PWA updates D44 (2026-11-29): host `PwaVersion` (SHA-256 of the PWA root, 12 hex) replaces `__SQUIRREL_VERSION__` in `/sw.js` (no-cache) and serves `/version.json`;
  static files get `Cache-Control: no-cache`. `sw.js`: cache `squirrel-<version>` (precache with `cache: 'reload'`), network-first navigations (3 s timeout, cached page offline),
  cache-first assets, no skipWaiting on install, `clients.claim()` only on the first install. Pure rules in `lib/sw-rules.js`, page logic in `lib/update.js`
  (path A: ready within 2 s and no interaction -> activate now; path B: on hide), drafts in `lib/draft.js` (kv keys `draft:note:<id>`, `draft:edit:<id>`),
  explicit IndexedDB `MIGRATIONS` in `lib/db.js` (still version 2). `tag-editor.js` got `onChange`, `initialInput`, `getDraft()` (extension copy synced).
  Check: `npm run check:install` runs `e2e/*.host.mjs` (install + `update.host.mjs`). `SQUIRREL_HOST_DLL` points at another host build.
  Phone: the old worker (before D44) has no SKIP_WAITING handler, so close the app once (swipe it away) and open it again. After that, updates are automatic.
- Note page close + list delete fade (2026-11-29): after a save, a note page opened by a share (`note.html?id=<id>&from=share`, set by the share-target redirect) awaits the IndexedDB commit, clears the draft, registers Background Sync (`squirrel-sync`) and posts a sync message (no network wait), then calls `window.close()`; when the close is blocked (after 400 ms) it shows "Saved ✓ — press Back to return" with a link to the list. Opened from the list (no `from`), it goes back to the list (`location.replace`). Logic in `lib/after-save.js`. List delete: "Deleted." shows 2.5 s, then fades out (no animation with `prefers-reduced-motion`) and leaves the DOM; focus moves to the next item, else the previous item, else the "Saved" heading (`lib/remove-item.js`). **Unverified**: real `window.close()` in the Android WebAPK after a share (test on the phone).
- Capture follow-ups (2026-11-29): list archive/unarchive that leaves the "Show" filter now works like delete: "Archived." / "Restored." for 2.5 s, then fade and remove, same focus rules (`list.js removeWithStatus`, `matchesArchived` in `lib/remove-item.js`); in "All" the item updates in place. Extension smoke test loads the extension with CDP `Extensions.loadUnpacked` over `--remote-debugging-pipe` (`web/e2e/browser.mjs` `pipe: true`), because Google Chrome 137+ ignores `--load-extension`: passes in headless Chrome 158 and Edge 158. Firefox: one manifest (no background script, gecko id, `data_collection_permissions`, min Firefox 140 / Android 142, 192 px icon key), popup and options call `browser.*` when present; `npm run lint:firefox` (web-ext 10.8.0) 0 errors, 0 warnings. **Unverified**: the extension in a real Firefox (not installed here): popup, permission prompt, SameSite=Lax cookie on the POST.
- F1 pipeline worker (2026-11-29): Core `IHandler`/`HandlerRegistry`/`PipelineRunner`/`JobProcessor`/`Sweeper` (no host types); handlers in `src/Squirrel.Pipeline`; host `src/Squirrel.Worker`
  (`dotnet run --project src/Squirrel.Worker --launch-profile postgres`). Port changes: `ICaptureStore.GetAsync` + `UpdatePipelineAsync` (writes only status, summary, steps; null when the item is gone),
  new `IContentStore` (InMemory = the in-memory store; Postgres table `capture_contents` with FK cascade; no Cosmos content store, the worker refuses Cosmos). Queue message gets optional `fromStep`
  (column `queue_jobs.from_step`). Migration `PipelineV1` is expand-only. Shared suite: `ContentStoreContract` + new store and queue cases (Cosmos ETag retry now 10 rounds with jitter).
  Contract: "Pipeline steps", `POST /api/captures/{id}/reprocess` (202/400/404). Worker skips `captured`/`sweep` jobs of items with a final status; poisons when a claim's attempts > `Worker:MaxAttempts`
  or the last allowed attempt fails, then sets `failed` with a `pipeline` step that says why. Claude flags: DESIGN D46. Tests never call the real CLI (`IClaudeCli` fake).
  Probe from the home connection (honest UA, 2026-11-29): Instagram reel 200 with full OpenGraph title + caption but 0 text; Reddit post 200 but an 8 KB shell titled "Reddit", no OpenGraph;
  YouTube 200 with OpenGraph title/description, 0 text; GitHub, arXiv, BBC summarised. Next: an extractor that uses OpenGraph description for Instagram/YouTube (DESIGN "Parked"), PWA reprocess button + step details.
- Architecture batch (2026-11-29, backlog `docs/reviews/2026-11-29-review-backlog.md`): contracts split into `docs/capture-contract.md` (client) and `docs/pipeline-contract.md` (queue, worker rules, steps, artifacts; D47 targets table).
  Queue (D50): `ProcessingMessage` gets `kind`/`lane` (null = pipeline run / default lane); port `ClaimAsync(lease, lane)`, `RenewAsync` (returns the job with the token to use), `ReleaseAsync` (attempt not counted), `IsEmptyAsync`.
  Postgres migration `QueueLanes` (expand-only: nullable `kind`, `lane`). Storage Queue: queue per lane `captures-<lane>` (made on enqueue), `priorAttempts` in the body after a release. Worker: `Worker:Lanes` (comma-separated, `default`), lease 2 min renewed every 40 s, shutdown releases and restores the status, sweep only when the queue is empty.
  Steps and plan (D51): `HandlerRegistry.Plan`, `PipelineContext` artifact bag (`Artifacts`: page.html, page.json, text, title), `IHandler.Inputs/Outputs/Configuration`, `StepConfig.Hash`, port `IStepStore` (Postgres `capture_steps`, migration `StepHistory` with the jsonb copy; InMemory). The runner writes each result to the history and to `captures.steps` (write removed; column dropped by migration `DropCapturesSteps`, #23). Contract v3: list items, `GET /api/captures/{id}`, PATCH returns a list item, `fromStep` extract, status `processed`.
  Worker robustness (D52): `ProcessClaudeCli` one timeout incl. stdin, broken pipe tolerated; `ClaudeOutput` kind `QuotaLimit` -> step/item status `blocked-quota`, job released for `Worker:QuotaDelay`; `HeartbeatWriter` (30 s) -> `worker_heartbeats` (migration `WorkerHeartbeats`), `/health` check `worker` (Postgres only).
  Stryker baselines (2026-11-29, full local runs, break set slightly below): Core 94.69% via Core.Tests (break 93; `JobProcessor.cs` is mutated by Worker.Tests instead),
  JobProcessor/Sweeper 59.13% via Worker.Tests `stryker-core.json` (break 56; survivors are mostly log lines and the lease timer), Pipeline 70.94% (`stryker-pipeline.json`, break 68),
  Worker host 53.97% (`stryker-worker.json`, break 50), Adapters 60.95% (break 58; was 75%: the Cosmos/Storage Queue code is emulator-only and grew with the lanes, and `AdapterServices` has no unit tests). Api 65.62% and Api.Web 74.10% not re-measured.
  `mutation.yml` runs Worker.Tests three times (matrix `config`); Worker.Tests references Core and Pipeline directly so Stryker finds them.
- S3 installer (2026-11-29, D54): merged from `parked/s3-installer`. `/health` keeps the SEC-6 rule (details only for loopback or an allowed user) and adds `migrations`, Postgres queue depth and `disk`.
  Release tarball: `app/`, `worker/`, `efbundle`, `deploy/proxmox/`, `VERSION` (`deploy/build-release.sh`). `release.yml` attests the tarball on a tag; attestations need the public repository.
  LXC: users `squirrel` (web) and `squirrel-worker`; env files `squirrel.env`, `worker.env` (Claude token), `migrate.env` (owner role, root only); DB roles `squirrel` (owner, migrations) and `squirrel_app` (DML, granted after each migration);
  nftables egress rejects private ranges (DNS, DHCP, loopback allowed); logs root-owned folder, one file per service, logrotate; `AllowedHosts` = host name + loopback; backups owned by `postgres` (0700).
  `ProcessClaudeCli` passes a minimal environment (system basics, `CLAUDE_CODE_*`, `ANTHROPIC_*`, `DISABLE_*`).
  Emulation: `bash deploy/test/test-install.sh` (Docker; it builds the base release again when the code changed, `SQUIRREL_TEST_REBUILD=1` always builds). Docker only: the test points `/etc/resolv.conf` at Docker's upstream resolver, because `flush ruleset` removes Docker's DNS NAT rules.
  The parked run had 40/43; the 3 failures were the backup folder (now owned by `postgres`) and the Docker DNS stand-in.
