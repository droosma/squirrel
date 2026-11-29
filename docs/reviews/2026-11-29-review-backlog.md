# Review backlog (2026-11-29)

Source: two adversarial reviews (Fable model) of `main` at `4ff3e52`: security + public-release audit (OWASP Top 10 2021, with 2025 notes), and code quality + architecture.
Each item has an id, a batch and a status. Agents update the status when they fix an item.

## Batch 1 — Security (before the public switch and before exposure)

| Id | Severity | Item | Location | Fix direction | Status |
|---|---|---|---|---|---|
| SEC-1 | High | SSRF: the worker fetches any http/https URL and follows redirects with no address check (loopback, RFC1918, 169.254/16, IPv6 ULA/link-local, DNS rebinding) | `src/Squirrel.Pipeline/GenericHttpFetch.cs` | Resolve the host, reject non-public addresses, connect to the validated IP (`SocketsHttpHandler.ConnectCallback`), re-check on every redirect. Tests incl. a redirect to a private address and `http://169.254.169.254/`. Egress nftables rules: see INST-3. | fixed: `PublicAddress` + `SafeConnect` (ConnectCallback connects to the checked IP, no proxy); own redirect loop checks every hop; blocked = `failed`, error `blocked-address: ...` (contract); `Fetch:AllowPrivateAddresses` Development only |
| SEC-2 | Medium | Open redirect: an absolute same-origin URL `https://<host>//evil.example/x` passes and gives `//evil.example/x` | `src/Squirrel.Api.Web/SquirrelAuth.cs` (`TryLocalRedirect`) | Run the resulting path through the same one-leading-slash check; tests for login and logout redirects. | fixed: the path of an absolute same-origin URL gets the one-slash check too |
| SEC-3 | Medium | CSRF defence is SameSite=Lax only; sibling subdomains are same-site; body read as JSON regardless of `Content-Type`; logout is a GET | `src/Squirrel.Api.Web/Program.cs`, `SquirrelAuth.cs` | Require `Content-Type: application/json` on POST/PATCH; check `Origin` / `Sec-Fetch-Site` (allow same origin and the extension origin); make logout POST (keep the PWA working). | fixed: `/api` POST/PATCH/DELETE need `Origin` = app or `Auth:ExtensionOrigins` (exact extension origins), else `Sec-Fetch-Site`; JSON `Content-Type` (415); logout is POST (PWA form button), GET shows a confirm page |
| SEC-4 | Medium | Request body read before the auth check; no size limit; no rate limit | `src/Squirrel.Api.Web/Program.cs` | Check the caller before reading the body; small request size limit on `/api`; document a Cloudflare rate rule. | fixed: caller checked in an endpoint filter before the body; 1 MiB limit (413); Cloudflare rate rule in README "Edge settings" |
| SEC-5 | Low/Med | No security headers | `src/Squirrel.Api.Web/Program.cs` | Strict CSP (no inline script in the PWA), `frame-ancestors 'none'`, `X-Content-Type-Options`, `Referrer-Policy`; HSTS at nginx (document). | fixed: CSP (self only, `frame-ancestors 'none'`), `nosniff`, `X-Frame-Options`, `Referrer-Policy: same-origin`; install check asserts no CSP violation; HSTS in README "Edge settings" |
| SEC-6 | Low | `/health` public and detailed | web host | Public: status only; details only for an allow-listed caller or localhost. | fixed: public body is status only; checks for loopback or an allowed user |
| SEC-7 | Low | Fake login guarded by one environment variable; `appsettings.Development.json` ships in publish | `SquirrelAuth.cs`, publish | Exclude the dev settings from publish and compile the fake login out of Release builds. | fixed: fake login compiled out of Release (startup refuses the setting); `appsettings.Development.json` not published (CI checks) |
| SEC-8 | Low | NUL characters in title/text/note give a 500 on Postgres and the PWA retries forever | `CaptureValidator` | Strip `\u0000` at capture; add a contract rule and an adapter-suite case. | fixed: contract rule; NUL removed from url/title/text/note/client (POST) and note (PATCH); adapter-suite case |
| SEC-9 | Low | Actions pinned to tags, not SHAs | `.github/workflows/` | Pin third-party actions to SHAs (or at least official ones to tags + Dependabot); `allowed_actions` setting once public. | fixed: all actions pinned to commit SHAs with version comments; `.github/dependabot.yml` (actions, nuget, npm). `allowed_actions` setting: at the public switch |
| SEC-10 | Low | Dev dependency advisories under `@azure/static-web-apps-cli` | `scripts/package.json` | Update or remove (parked Azure flow). | accepted: 2.1.0 is the newest SWA CLI; `npm audit fix` only downgrades to 1.1.3. Local tooling for the parked Azure flow, not shipped (README) |

## Batch 2 — Robustness (bugs)

| Id | Item | Location | Fix direction | Status |
|---|---|---|---|---|
| BUG-1 | A note typed after the 10-minute promotion is lost ("already synced") | `web/lib/sync.js`, `web/note.js` | Do not promote an id with a draft; if the record is gone at save, send `PATCH /api/captures/{id}`. | fixed (promotion takes the draft's note and tags; a save after the sync sends PATCH, offline keeps the draft) |
| BUG-2 | Worker can hang: body read has no timeout (`ResponseHeadersRead`); CLI stdin write happens before the timeout; early CLI exit hides `blocked-auth` | `GenericHttpFetch.cs`, `ProcessClaudeCli.cs` | One linked `CancelAfter` around the whole fetch and the whole CLI call; tolerate broken pipe; parse stdout anyway. | partly fixed: fetch part (one timeout around the whole fetch incl. body read, `TimeoutException`). CLI part open |
| BUG-3 | Claude usage limit fails the backlog after 5 quick attempts | `ClaudeCodeHeadless.cs`, `JobProcessor` | `blocked-quota` outcome: long delay, attempt not counted (or pause the lane). | open |
| BUG-4 | Sweep enqueues duplicates during a backlog | `JobProcessor` / `Sweeper` | Sweep only when the queue is idle, or skip items with a pending job. | fixed: the sweep runs only when the queue is empty (`IsEmpty` in the port and the shared suite), so it never queues a second job (D50) |
| BUG-5 | Charsets: no `CodePagesEncodingProvider`; `<meta charset>` ignored | `GenericHttpFetch.cs` | Register the provider; honor meta charset. | fixed: `CodePagesEncodingProvider` registered; header charset, then `<meta charset>` / `http-equiv`, then UTF-8; BOM wins |
| BUG-6 | Service worker version skew: new HTML with old cached JS until activation | `web/sw.js` | Serve navigations from the same versioned cache when a controller exists; network-first only to detect updates. | fixed (versioned host: navigations cache-first; `update.host.mjs` checks HTML and JS versions per load) |
| BUG-7 | Shutdown mid-run leaves the item `processing` and burns an attempt; `CompleteAsync` result ignored; `PoisonAsync` marks failed even when the lease was lost | `JobProcessor` | Abandon on cancel; honor lease-lost results. | fixed: shutdown releases the job (attempt not counted, new port operation `Release`) and sets the status back when it is still `processing`; lost leases on complete/abandon/release/poison are logged and change nothing (poison does not fail the item) |
| BUG-8 | No worker heartbeat in `/health` (D37) | worker, web host | Heartbeat row/timestamp; `/health` detail shows it. | open |
| BUG-9 | List API returns full `text` and all step results for up to 100 items | `CaptureItem` as wire DTO | A list projection (summary fields only); item detail endpoint for steps. | fixed: contract v3: `GET /api/captures` returns list items (Postgres and Cosmos read no text/steps), `GET /api/captures/{id}` returns the full item with the latest result per step, PATCH returns the list item; PWA unchanged (it reads neither field), mock API updated |
| TEST-1 | No Stryker config for Worker/Pipeline; JobProcessor/Sweeper tested only from Worker.Tests; stale baselines; CI does not run `pwa.e2e.mjs` | tests, workflows | Add configs + matrix entries; measure baselines; run PWA E2E in CI. | open (PWA E2E in CI: fixed) |

## Batch 3 — Architecture (decided: do it now, 2026-11-29)

| Id | Item | Fix direction | Status |
|---|---|---|---|
| ARCH-1 | Pipeline hard-wired to fetch → extract → summarise (fixed context slots, `fromStep` two values, "no summary = failed") | Registry returns an ordered plan per item; context = keyed bag of artifacts backed by `IContentStore`; any step resumes from stored outputs. No DAG engine. | fixed: `HandlerRegistry.Plan(item)`; context = artifact bag stored through `IContentStore`; handlers declare inputs/outputs; `fromStep` fetch/extract/summarise resumes when the stored inputs exist; `processed` when the plan has no summarise step (D51) |
| ARCH-2 | Step results replaced in place in a jsonb column; no run id; `Version` hand-set | `capture_steps` table (expand-only) with run id and a config hash (handler version + prompt + model); history kept; item list reads shrink. | fixed: `capture_steps` (expand-only migration `StepHistory`, copies the jsonb results), run id and config hash per result, history kept; jsonb still written this release for rollback; new port `IStepStore` + shared suite (InMemory, Postgres; none on Azure, D47) |
| ARCH-3 | Queue item-scoped and single-lane; no lease renewal | Nullable `kind` and `lane`; `RenewAsync` in the port and the shared suite (Storage Queue via `UpdateMessage`). No parallel workers yet. | fixed: nullable `kind`/`lane` (Postgres columns, expand-only migration `QueueLanes`; Storage Queue: one queue per lane), claim per lane, `Renew` and `Release` in the port and the shared suite; one worker loop polls `Worker:Lanes` in priority order and renews the lease while a job runs (D50) |
| ARCH-4 | Contract mixes client API and internal pipeline shapes | Split `docs/capture-contract.md` (client API) and `docs/pipeline-contract.md` (queue messages, steps, artifacts). | fixed: `docs/pipeline-contract.md` holds the queue message, worker rules, steps, handler results and the content store; the client contract keeps endpoints, item fields, status meanings and the step entry shape |
| ARCH-5 | Azure path drifting | Decided: Azure is a capture-only target (D47). Stop adding pipeline behaviour to Cosmos; document it. | fixed: both contracts and CLAUDE.md state it; `docs/pipeline-contract.md` "Targets" lists what Azure does not support |

## Batch 4 — Release and installer

| Id | Item | Fix direction | Status |
|---|---|---|---|
| REL-1 | Deploy run logs and deployment records expose Azure IDs | Delete before the public switch (approved). | open |
| REL-2 | Federated credential and `production` environment live without protection | Delete while Azure is parked (approved); `infra/bootstrap.ps1` recreates them. | open |
| REL-3 | Subscription ID in the tree (`infra/bootstrap.ps1`) and history; IDs in PROGRESS.md | Parameterize; scrub PROGRESS.md; squash history to one commit before going public (approved). | open |
| REL-4 | No license | MIT (approved). | open |
| INST-1 | Installer trust chain: `curl | bash` from a mutable branch; checksum from the same release; missing checksum only warns | Pin to a tag/commit; build provenance attestation + `gh attestation verify`; missing checksum fatal; branch/tag rulesets + 2FA. | open |
| INST-2 | One service user holds every secret; DB role owns the DB; CLI child inherits the full environment | Separate users/env files for web and worker; Claude token readable only by the worker; DML-only role for hosts, migration role for `efbundle`; minimal CLI environment. | open |
| INST-3 | No egress control from the LXC | nftables output rules: drop private ranges except DNS and loopback Postgres. | open |
| INST-4 | Worker not installed by the installer; root cron logs into a user-owned folder; unquoted tarball name; no log rotation; `AllowedHosts=*` | Add the worker service; fix the cron/log ownership; quote; logrotate; set `AllowedHosts`. | open |

## Notes

| Id | Item | Status |
|---|---|---|
| FLAKY-1 | `update.host.mjs` path A failed on CI runners: the new worker's install ran during the page load and could take longer than the 2 s startup window, so the page correctly chose "on hide" and the test timed out. | fixed: the test installs the new version first (on `/version.json`, no update logic), waits until it is waiting, then loads the page; 10/10 local runs |
| AZ-LOGOUT | On the parked Azure (SWA) host, `/.auth/logout` is owned by SWA and logs out on GET; the PWA's POST logout form may not work there. Revisit when the Azure capture target is resumed (D47). | accepted (Azure parked) |
