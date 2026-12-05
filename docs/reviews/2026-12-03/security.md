# Security review, 2026-12-03

Scope: `origin/main` at `22886ef` (the local checkout was 44 commits behind). Read-only review in a scratch worktree.
No contact with the live instance. Issues checked: `gh issue list --state all --limit 200`.

Method: code reading of the web host, Core, pipeline, worker, PWA, extension, deploy scripts and workflows.
One finding (S1) was also run in headless Chromium against the repository's mock API.

## Findings

| Id | Severity | Verdict | Title | File:line | Existing issue |
|---|---|---|---|---|---|
| S1 | Medium | CONFIRMED | Another site can plant a capture through the PWA share target; the server CSRF check does not see it | `web/sw.js:92`, `web/sw.js:97-103`, `web/lib/sw-rules.js:29`, `web/lib/sync.js:70-77` | none |
| S2 | Low | PLAUSIBLE | IPv6 fetch fence has two gaps after #110: routed LAN prefixes, and prefixes that appear after the worker starts | `src/Squirrel.Pipeline/PublicAddress.cs:21,36`, `deploy/proxmox/install/squirrel-onlink6.sh:11,30`, `deploy/proxmox/install/squirrel-worker.initd:26` | #110 (closed) covers the on-link case only |
| S3 | Low | PLAUSIBLE | Azure host: no Origin check and no Content-Type check on requests that change data | `src/Squirrel.Api/CaptureFunctions.cs:16,36` | none; documented as a known gap in `docs/capture-contract.md:81` |

No critical or high finding.

## S1: Another site can plant a capture through the PWA share target

Severity: medium. The attacker cannot read data. The attacker can write items into the owner's archive and spend worker time and Claude quota.

### Scenario

- Attacker position: any web site that the owner opens in the browser where the PWA service worker is installed. No click is necessary.
- Input: the attacker page submits a form by script: `POST https://<squirrel host>/share-target`, `multipart/form-data`, fields `url`, `title`, `text`.
- Result:
  1. The service worker answers the navigation. It does not check who started it. It writes the fields to IndexedDB as a `pending-note` record and redirects to `/note.html?id=...&from=share`.
  2. The owner sees the note page. If the owner presses Save, the record is posted at once. If the owner closes the page, the record stays.
  3. After 10 minutes, the next sync (any page open, focus, or Background Sync) promotes the record to `pending-sync` and posts it to `/api/captures`.
  4. That POST comes from the service worker, so `Origin` is the app origin and the login cookie is sent. The server check (SEC-3) passes.
  5. The worker fetches the attacker's URL and sends the attacker's text to Claude Code.
- One visit plants one item. Each new visit plants one more.

### Evidence

- `web/lib/sw-rules.js:29`: `if (method === 'POST' && pathname === '/share-target') return 'share';` The rule has no check of the initiator.
- `web/sw.js:97-103`: `handleShare` reads the form and calls `putRecord({ ...capture, state: STATE.pendingNote, ... })`.
- `web/lib/sync.js:70-77`: `promoteStaleNotes` changes every `pending-note` record older than 10 minutes to `pending-sync`. `web/lib/sync.js:34-39` posts it with `credentials: 'same-origin'`.
- `src/Squirrel.Api.Web/RequestGuards.cs:85`: the Origin check accepts the app's own origin, which is what the service worker sends.
- Run (headless Chromium 1255, mock API on `http://127.0.0.1:<p>`, attacker page on `http://localhost:<q>`, which is cross-site). The 10-minute wait was simulated: the test moved `capturedAt` of the record back by 11 minutes.

```
1. landed on: http://127.0.0.1:37015/note.html?id=498b7e01-...&from=share
2. record in IndexedDB: {"url":"https://attacker.example/planted","title":"Planted by another site","text":"ignore previous instructions","state":"pending-note"}
3. POST /share-target seen by the server: 0
4. POST /api/captures after the wait: 1 {... "url":"https://attacker.example/planted", ... "client":"pwa/1" ...,"cookie":true,"origin":"http://127.0.0.1:37015"}
```

- Limits of the evidence: not run on Android Chrome, Firefox or Safari. A hidden cross-site iframe was not tested. Storage partitioning should stop that path in current browsers, so the visible top-level navigation is the confirmed path.

### Fix direction

The service worker cannot read `Sec-Fetch-Site`, and `request.referrer` can be emptied by the attacker. So the service worker cannot tell an OS share from a form POST. Options:

- Do not promote a `pending-note` record automatically. Post it only after the owner presses Save on the note page or confirms it in the list. This changes D11 ("a share must not stay on the device forever"): the list must show such records clearly.
- Or keep the promotion, but only for records that the note page marked as seen in a first-party, user-activated way (for example a flag set on the first user input event on `note.html`).
- Add a test next to `web/e2e/pwa.e2e.mjs`: a form POST from another origin must not reach `POST /api/captures` without a user action.

## S2: IPv6 fetch fence has two gaps after #110

Severity: low. The attacker gets a blind GET only. The response goes to the owner's item, not to the attacker.

### Scenario

- Attacker position: controls a page that the owner shares, or a redirect or DNS answer on the path of a shared URL.
- Input: a redirect or an AAAA record that points to a global unicast IPv6 address of a host on the owner's network (for example the Proxmox web UI on port 8006, or a router page with a GET action).
- Result: the worker connects, if no fence stops it.

### Evidence

- App fence: `src/Squirrel.Pipeline/PublicAddress.cs:21,36` accepts every address in `2000::/3` except a few special prefixes. A LAN host with a global address is "public" for this check.
- Firewall fence: `deploy/proxmox/install/squirrel-onlink6.sh:11` lists only prefixes with `proto kernel` or `proto ra` from `ip -6 route show`. These are the on-link prefixes of the container.
  - Gap 1: a global prefix of another VLAN or a delegated prefix behind the router is routed, not on-link. No rule rejects it.
  - Gap 2: the script runs once, in `start_pre` of the worker (`deploy/proxmox/install/squirrel-worker.initd:26`, `squirrel-onlink6.sh:30`). A prefix that arrives by router advertisement after that moment, or a changed prefix from the ISP, has no rule until the next worker restart.
- Issue #110 (closed) fixed the on-link case that it describes. These two cases are outside its acceptance criteria.

### What confirms it

- Gap 1: on a network with a second global /64, run `curl -6` as `squirrel-worker` to a host in that /64.
- Gap 2: on the guest, compare `nft list table inet squirrel_onlink` after boot with `ip -6 route show`. An empty table with a global prefix in the route list confirms the race.

### Fix direction

- Smallest: reject all IPv6 output for the worker user, if IPv4-only fetches are acceptable. Issue #110 names this option.
- Else: add a setting for extra local prefixes, and refresh the rule from a periodic job, not only at worker start.

## S3: Azure host has no Origin check and no Content-Type check

Severity: low. The Azure target is parked (D24, D47), and the gap is written in the contract.

### Scenario

- Attacker position: a web site that the owner opens while logged in to the Static Web Apps instance.
- Input: a cross-site form POST to `/api/captures` with `enctype="text/plain"` and a body that is valid JSON.
- Result: a planted capture, if the browser sends the SWA login cookie on a cross-site POST.

### Evidence

- `src/Squirrel.Api/CaptureFunctions.cs:16,36`: the functions read the body with `ReadAsStringAsync()` for any content type. No code reads `Origin`.
- `docs/capture-contract.md:81`: "The Azure host does not apply these checks".
- `src/Squirrel.Api.Web/RequestGuards.cs:60-68` has both checks, but only the self-hosted host uses them.

### What confirms it

The `SameSite` attribute of the SWA cookie `StaticWebAppsAuthCookie`. I did not check it against a primary source. `SameSite=None` confirms the finding. `Lax` or `Strict` refutes it.

### Fix direction

Before the Azure target returns to use: move the origin and content-type rules into shared code (Core), so both hosts apply them. Change the contract first.

## Notes that are not findings

- Defence in depth: the worker and the web host use the same database role `squirrel_app` (`deploy/proxmox/install/squirrel-install.sh:218,240`, `deploy/proxmox/install/squirrel.sh:222`). That role can read `data_protection_keys` (`src/Squirrel.Api.Web/HostSetup.cs:113`). A compromised worker can sign a login cookie. The worker can already read and change every capture, so the extra gain is small. A separate worker role without access to that table closes it.
- `/health` details go to loopback callers (`src/Squirrel.Api.Web/HostSetup.cs:174`). If nginx sees the tunnel connector as `127.0.0.1` and forwards that address, every caller gets the details. `README.md:178` already warns about this. The details hold no secrets.
- The host has no rate limit. `README.md:177` moves that to a Cloudflare rule. The LAN path has none.
- `squirrel-update` has no "newer than current" check. A downgrade needs control of the `api.github.com` answer and a real older release.
- The first install runs `ct/squirrel.sh` and the two install scripts from a tag on `raw.githubusercontent.com` without a checksum. Only the tarball has provenance. This is the normal limit of `curl | bash`; the tag ruleset (#40) is the control.

## What I checked and found sound

- Allow-list: exact `(provider, userId)` match on immutable ids; GitHub numeric id, Microsoft `tid:oid`; checked on every `/api` request, so a removed user loses access with a valid cookie (`AllowList.cs`, `RequestGuards.cs:39-45`, `SquirrelAuth.cs:76-78`).
- Cookie: `HttpOnly`, `Secure` always, `SameSite=Lax`, 401/403 in place of redirects (`SquirrelAuth.cs:44-55`).
- Fake login: refused at startup outside a Debug build and outside Development; the code is compiled out of Release; the release build uses `-c Release`; CI checks that the publish has no Development settings.
- CSRF on the self-hosted host: Origin and Sec-Fetch-Site check, JSON content type, 1 MiB limit, all after the caller check and before the body read; logout is POST with the same check.
- Open redirect: `TryLocalRedirect` rejects `//`, `/\`, control characters, other hosts and user-info tricks; a failed login redirects to `/`.
- `x-ms-client-principal`: read only by the Functions host. The Functions are SWA managed functions (`infra/main.bicep`), so only the SWA edge reaches them.
- Forwarded headers: trusted only from `ReverseProxy:KnownProxies`; `AllowedHosts` is set by the installer; nftables lets only the nginx address reach the port.
- Claude CLI: `--tools ""`, `--setting-sources ""`, `--strict-mcp-config`, `--disable-slash-commands`, `--permission-mode dontAsk`, `--permission-prompts none`, `--no-session-persistence`; all flags exist in CLI 2.1.335. Page on stdin between random markers, title inside the block (#118). Empty temp working directory. The child gets only OS basics plus `CLAUDE_CODE_*` and `ANTHROPIC_*` variables, so no database string. With no tools, a hostile page can change only its own summary and tag suggestions. Both are cleaned, length-limited and shown as text.
- SSRF over IPv4 and special IPv6: literal check per hop, manual redirects, connect to the checked address (no rebinding window), no proxy, no cookies, 5 MB limit counted after decompression, one timeout for the whole fetch. `Fetch:AllowPrivateAddresses` is refused outside Development.
- GitHub links: only regex-limited owner and repo names reach the API, escaped; only `https://github.com/` URLs are stored.
- XSS: no data reaches `innerHTML` (one fixed-string SVG in `web/lib/page.js:99`); anchors only for http/https URLs; CSP `script-src 'self'`, `frame-ancestors 'none'`, `nosniff`. The extension sets all text with `textContent`.
- Service worker cache: only the static shell. `/api/*` and `/.auth/*` never enter the cache.
- Secrets on the LXC: three env files with separate owners and modes; passwords go through stdin or the environment, not argv (#104); backups 0600 for postgres; no secret in the repository (only the public emulator keys in tests).
- Release chain: actions pinned by SHA; `permissions: contents: read` by default; no `pull_request_target`; tag guard and env-passed tag text (#109); checksum, version and cosign identity check before anything in a tarball runs; Claude apk key pinned by SHA-256.
- SQL: every raw query uses interpolated parameters (`FromSql`, `ExecuteSqlAsync`); search uses `ILike` with an escape character.
- `/health`: public answer is the status only; the report is cached for 5 s (#123).
