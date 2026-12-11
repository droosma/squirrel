# Code quality review, 2026-12-03

> History note (D87): this document is a dated snapshot written when the base OS was Alpine. Alpine, `apk`, OpenRC and musl references below are history. The base OS is now Ubuntu 24.04 LTS (DESIGN.md D87).

Scope: `origin/main` at commit `22886ef`. Read in a scratch worktree. Nothing in the repository changed except this file.

Method: I read the source of every finding. Two findings have a small local check (a Node script, a Bash script).
The .NET runtime on this machine is broken (`/usr/lib/dotnet/host/fxr` is missing), so I ran no .NET build and no .NET test.
A finding that needs a .NET run to prove it has the verdict PLAUSIBLE.

Existing issues: I compared each finding with `gh issue list --state all --limit 200`. No finding has an issue.
No finding repeats #99 to #128.

## Findings

| Id | Severity | Verdict | Title | File:line | Issue |
|---|---|---|---|---|---|
| CQ-1 | medium | CONFIRMED (Node check) | PWA: a note saved while the sync POST runs is lost, and the page says "Saved and synced." | `web/note.js:86-94`, `web/lib/sync.js:47` | none |
| CQ-2 | medium | CONFIRMED (Bash check) | squirrel-update: a failed service restart ends the script before the health gate and the switch back | `deploy/proxmox/install/squirrel.sh:296` (also 307, 323, 372) | none |
| CQ-3 | medium | PLAUSIBLE | A cut inside a surrogate pair gives a string that PostgreSQL text cannot take; the item fails after 5 attempts | `src/Squirrel.Pipeline/InstagramCaptionExtract.cs:49` and 4 more places | none |
| CQ-4 | low | CONFIRMED | PWA live refresh does not update the heading (`displayTitle`) or the links | `web/list.js:315-336` | none |
| CQ-5 | low | CONFIRMED | Reprocess `fromStep: links` on an item with no summary sets `summarised` with `summary` null | `src/Squirrel.Core/Pipeline/PipelineRunner.cs:108-115` | none |
| CQ-6 | low | CONFIRMED | Poison succeeds, then `MarkFailedAsync` throws: the item stays `processing` with no job | `src/Squirrel.Core/Pipeline/JobProcessor.cs:181-184` | none |
| CQ-7 | low | PLAUSIBLE | Claude CLI: the read of stdout and stderr after the exit has no timeout | `src/Squirrel.Pipeline/ProcessClaudeCli.cs:66-81` | none |
| CQ-8 | low | CONFIRMED | Health gate: a beat of the old worker in the same second as the restart passes the gate | `deploy/proxmox/install/squirrel.sh:196-201` | none |
| CQ-9 | low | CONFIRMED | Links step: up to 5 lookups, the contract says at most 3 requests | `src/Squirrel.Pipeline/GitHubLinks.cs:188,248` | none |
| CQ-10 | low | CONFIRMED | Extension: a rejected pending capture is deleted with no message; 413 and 415 block the pending queue | `extension/popup.js:125-140`, `extension/lib/capture.js:138-144` | none |
| CQ-11 | low | PLAUSIBLE | Search: case rules for non-ASCII text differ per adapter, and the shared suite does not define them | `src/Squirrel.Adapters/Postgres/PostgresCaptureStore.cs:60` | none |
| CQ-12 | low | PLAUSIBLE | Fetch: `charset=utf-7` throws `NotSupportedException`, so the page is fetched 5 times and then fails | `src/Squirrel.Pipeline/GenericHttpFetch.cs:266-281` | none |
| CQ-13 | low | CONFIRMED | PWA list: a reload after a sync replaces the list and can show an older response | `web/list.js:51-58,162-203` | none |
| CQ-14 | nit | CONFIRMED | Stale comments, and `Microsoft.Extensions.*` 11.0.0 packages on `net10.0` | several | #3 is related |

## CQ-1: PWA: a note saved while the sync POST runs is lost

Severity: medium. Verdict: CONFIRMED.

Scenario:

1. A record is in state `pending-sync` on the device. For example, the sync promoted it after 10 minutes (`web/lib/sync.js:70`), or the user opened it from the list ("Edit tags or note").
2. The service worker starts `POST /api/captures` with the record as it is now (`web/lib/sync.js:34-41`). On a slow mobile network the POST takes seconds.
3. The user presses Save on the note page. `save()` reads the record, finds it, and writes it back with the new note and tags (`web/note.js:86-94`). Then it clears the draft (`web/note.js:97`).
4. The POST returns 201. The sync deletes the local record without a check (`web/lib/sync.js:47`).

Result: the server has the item without the new note and tags. The local copy and the draft are gone. The note page shows "Saved and synced." because the record is not local any more (`web/note.js:30-34`).

The other order loses the note too: `getRecord` finds the record, the sync removes it, `putRecord` creates it again, the next sync posts it, the server answers 200 and ignores the note (contract: "On 200 the server changes nothing"), and the sync removes it.

Evidence: `/tmp/claude-1000/s/729751808533/scratchpad/demo/race.mjs` runs `syncPending` with a fake store, changes the record while the POST is open, and prints `posted note: null local record after sync: undefined`.

Fix direction: after a 200 or 201, remove the record only when it is the record that was sent (compare `updatedAt`). If it changed, send its note and tags with PATCH, or keep it for a PATCH. One check in `sync.js` covers both orders.

## CQ-2: squirrel-update: a failed service restart skips the health gate and the switch back

Severity: medium. Verdict: CONFIRMED.

`squirrel.sh` runs with `set -euo pipefail` (line 20). `cmd_update` calls `restart_services` as a plain statement (line 296). `restart_services` runs `rc-service "$service" restart >/dev/null` (line 179).

Scenario: the new release's OpenRC script fails in `start_pre`. For example `squirrel-onlink6.sh` returns 1 (`deploy/proxmox/install/squirrel-worker.initd`, `start_pre`), or `need nftables` fails. `rc-service` returns non-zero. `errexit` ends the script at line 296.

Result: `current` points to the new release, one or both services are down, `wait_healthy` never runs, and the switch back to the old release (lines 304-309) never runs. `previous` is not written, so `squirrel-rollback` has no target after a first update.

The same call is at line 307 (the switch back), line 323 (`cmd_rollback`) and line 372 (`cmd_os_upgrade`).

Evidence: `/tmp/claude-1000/s/729751808533/scratchpad/demo/errexit.sh` has the same shape and exits 1 before the health gate line.

Fix direction: `restart_services || true` before `wait_healthy` (the gate decides), or `if ! restart_services; then` go to the switch back. Add a case to `deploy/test/test-health-gate.sh` where `rc-service restart` fails.

## CQ-3: a cut inside a surrogate pair fails the item

Severity: medium. Verdict: PLAUSIBLE. The cut is confirmed by reading. The Npgsql error is not run.

Five places cut a string by UTF-16 index and do not look at surrogate pairs:

| Place | Cut | Goes to |
|---|---|---|
| `src/Squirrel.Pipeline/InstagramCaptionExtract.cs:49` | `sentence[..80]` | artifact `title` (`capture_contents.text`), then `captures.display_title` |
| `src/Squirrel.Pipeline/ReadabilityExtract.cs:120` | `text[..1000]` (page title) | artifact `title` |
| `src/Squirrel.Core/Pipeline/PipelineRunner.cs:128` | `title[..200]` | `captures.display_title` |
| `src/Squirrel.Pipeline/ClaudeCodeHeadless.cs:162` | `text[..2000]` | `captures.summary` |
| `src/Squirrel.Pipeline/ClaudeCodeHeadless.cs:276` | `text[..500]` | `capture_steps.error` |

`CaptureValidator.Truncate` (`src/Squirrel.Core/CaptureValidator.cs:80-89`) does this correctly for `title` and `text` of a capture.

Scenario: an Instagram caption whose first sentence is longer than 80 UTF-16 units and has an emoji at units 80 and 81. Instagram captions hold many emoji. The title ends with a lone high surrogate. The extract step is `done`. The runner then saves the artifact (`PipelineRunner.cs:81-87`). Npgsql encodes text with a strict UTF-8 encoder, so the save throws. The run is a transient failure, the same input fails 5 times, and the item ends `failed` with "Stopped after 5 attempts". For the `display_title` and `summary` cases, each of the 5 attempts makes a Claude call first.

What confirms it: a `ContentStoreContract` test that saves `"a\uD83D"` on PostgreSQL. If it throws `EncoderFallbackException`, the finding is confirmed.

Fix direction: use `CaptureValidator.Truncate` in the five places.

## CQ-4: PWA live refresh does not update the heading or the links

Severity: low. Verdict: CONFIRMED.

`serverItem` builds the heading from `item.displayTitle || item.title` and adds the links list (`web/list.js:213-233`). `applyItem`, which the watch calls when an item changes, updates the badge, the status help, the summary, the tags, the suggestions and the step panel (`web/list.js:315-336`). It does not update the heading or the links.

Scenario: the user shares an Instagram reel and keeps the list open. The worker finishes. The row gets the summary, but the heading stays the URL and no "Link:" row shows. A reload shows `shadcn-ui/ui` and the link. D60 and D59 say the client shows them.

The e2e test covers only the first render (`web/e2e/pwa.e2e.mjs:518-546`).

Fix direction: in `pollOne`, when the item is settled, replace the row with `serverItem(item)` if no edit form is open. Else update the `h3` and the `.links` list in `applyItem`.

## CQ-5: reprocess from `links` can give `summarised` with no summary

Severity: low. Verdict: CONFIRMED by reading. The PWA does not offer `links` (`web/lib/list-api.js:97`), so only a direct API call reaches it.

Scenario: an item has the `text` artifact and status `blocked-auth` (the summary step could not log in). `POST /api/captures/{id}/reprocess` with `{"fromStep":"links"}`. The run starts at `links` (the inputs are stored). `summariseRan` is false (`PipelineRunner.cs:108`), so the "no summary" check does not run. Line 115 sets `Status = Summarised` and `Summary = context.Summary ?? i.Summary`, which is null.

Result: status `summarised`, `summary` null. `docs/pipeline-contract.md` ("Item status"): `summarised` means "it gave a summary. `summary` holds the text". The item also leaves `blocked-auth`, so the user no longer sees that it needs a reprocess.

Fix direction: when the run starts after `summarise` and the stored summary is null, start the run at the first step, as for a missing artifact. The fix for #102 covered only the item that has a summary.

## CQ-6: poison, then a store error, leaves the item in `processing`

Severity: low. Verdict: CONFIRMED by reading. The window is narrow.

`PoisonAsync` moves the job to the poison store, then calls `runner.MarkFailedAsync` (`JobProcessor.cs:181-184`). If `MarkFailedAsync` throws (the last failures were store errors, so this is the likely moment), the exception goes to the worker loop. The job is poisoned, so no claim returns it. The item stays `processing`. The sweep queues only `captured` items (`JobProcessor.cs:275`), so nothing repairs the item. The PWA shows "Processing…" and then "Still processing. Reload later."

Fix direction: mark the item failed first, then poison. If the poison fails, the job comes back and the claim check at line 91 poisons it again. Or let the sweep also take `processing` items when the queue is empty.

## CQ-7: Claude CLI output read has no timeout

Severity: low. Verdict: PLAUSIBLE.

`RunAsync` starts `ReadToEndAsync(CancellationToken.None)` on stdout and stderr (lines 66-67). The timeout token covers the input write and `WaitForExitAsync` (lines 70-71). After a normal exit, line 81 awaits both reads with no limit. A read ends only when every holder of the pipe closes it.

Scenario: the CLI exits, but a child process that inherited stdout or stderr still runs (a helper, an updater, an MCP process). `await stdout` never ends. The worker loop stops. The lease keeper renews the lease forever and the heartbeat writer still beats, so `/health` says the worker is healthy while the queue does not move.

What confirms it: a test CLI script that starts a background `sleep 600` with inherited stdout and exits.

Fix direction: `await Task.WhenAll(stdout, stderr).WaitAsync(limit.Token)` and kill the process tree on the timeout, as for the wait.

## CQ-8: health gate accepts a beat from the same second

Severity: low. Verdict: CONFIRMED by reading.

`wait_healthy` passes when the beat, cut to whole seconds, is not less than `since` (`squirrel.sh:200`). `since` is taken just before the restart (line 295). An old worker that wrote its beat in that same second passes the gate. The old worker beats every 30 seconds, so about 1 update in 30 has a gate that proves nothing about the new worker. The comment at line 195 names the whole-second compare as a shortcut, but not this effect. This is the rest of #103.

Fix direction: `sleep 1` after `now_utc` and before the restart, or require the beat to be greater than `since`.

## CQ-9: links step makes more requests than the contract allows

Severity: low. Verdict: CONFIRMED.

`docs/pipeline-contract.md:188`: "At most 3 GitHub requests per item (2 lookups and 1 search)." Step 1 of the same section says "Every `github.com/<owner>/<repo>` in the text".
The code asks GitHub for up to 5 caption candidates (`GitHubLinks.cs:188`, `:248`). So a caption with 5 repository URLs makes 5 requests, and each can retry 3 times. The contract text and the code agree on neither number.

Fix direction: decide the limit, then change the contract first (CLAUDE.md), then `MaxCaptionRepos`. Without a token the budget is 60 requests per hour.

## CQ-10: extension pending queue

Severity: low. Verdict: CONFIRMED by reading.

1. `sendPending` removes a capture when the answer is `rejected` (400) and shows nothing: `stopped` is `rejected`, `left` is 0, so no status line (`extension/popup.js:125-140`). The PWA keeps such a record as `rejected` and shows the server message.
2. `outcome` maps every other status to `retry` (`extension/lib/capture.js:138-144`). A 413 or 415 gives "the server is not reachable", stays pending forever, and the `break` at `popup.js:131` stops every later pending capture behind it. #116 fixed this for the PWA only.

Fix direction: treat 413 and 415 as `rejected`, and show the count of rejected pending captures with the server message before the removal.

## CQ-11: search case rules for non-ASCII text are not defined by the suite

Severity: low. Verdict: PLAUSIBLE.

The contract says the match is case-insensitive. The in-memory store uses `OrdinalIgnoreCase` (`src/Squirrel.Core/Ports.cs:265`). PostgreSQL uses `ILIKE` (`PostgresCaptureStore.cs:60`), which folds case with the database locale. With a `C` locale, `ILIKE` does not fold `É` and `é`. The installer runs `rc-service postgresql setup` and sets no locale. The shared suite tests only ASCII case and one accent case (`tests/Squirrel.Adapters.Tests/CaptureStoreContract.cs:304-352`). So the adapters can differ and no test sees it (CLAUDE.md: no behavior that the suite does not define).

What confirms it: `SHOW lc_ctype` on the instance, and a suite case that searches `CAFÉ` for a note with `café`.

Fix direction: add the suite case. If PostgreSQL fails it, create the database with a UTF-8 locale or an ICU collation.

## CQ-12: fetch throws on `charset=utf-7`

Severity: low. Verdict: PLAUSIBLE.

`EncodingFor` catches only `ArgumentException` (`GenericHttpFetch.cs:273-280`). On current .NET, `Encoding.GetEncoding("utf-7")` throws `NotSupportedException`. The handler then throws, the worker treats it as transient, fetches the same site 5 times with back-off, and the item ends `failed` instead of falling back to UTF-8.

What confirms it: a `GenericHttpFetchTests` case with `Content-Type: text/html; charset=utf-7`.

Fix direction: catch `NotSupportedException` too.

## CQ-13: list reload after a sync

Severity: low. Verdict: CONFIRMED by reading.

`loadServer()` runs at page start and again on each `sync-result` with `synced > 0` (`web/list.js:48`, `:51-58`). The calls have no order check.

- Two calls are open at once at page start when a share syncs. If the first response comes last, `replaceChildren` (line 187) shows the list without the new item.
- A reload replaces the whole list. Pages loaded with "More" go away, and `continuationToken` goes back to page 1. An open edit form comes back only from its draft, which is written 300 ms after the last input (`web/lib/draft.js:5`).

Fix direction: a request counter in `loadServer`; ignore a response that is not the latest. On `sync-result`, add the new items at the top instead of a full replace.

## CQ-14: nits

- `src/Squirrel.Core/CaptureEndpoints.cs:130`: the comment lists `fetch, extract, summarise`; the code and the contract also allow `links`.
- `src/Squirrel.Core/Ports.cs:153`: the comment says terms match `note, title or url`; the code also matches `displayTitle`.
- `extension/lib/capture.js:103`: the doc comment of `buildBody` sits above `ignoreWhileRunning`.
- `src/Squirrel.Adapters/CosmosCaptureStore.cs:13-14`: two `<summary>` blocks on one constant.
- `src/Squirrel.Core/Squirrel.Core.csproj:8`, `src/Squirrel.Adapters/Squirrel.Adapters.csproj:20`, `tests/Squirrel.Adapters.Tests/Squirrel.Adapters.Tests.csproj:21`: `Microsoft.Extensions.*` 11.0.0 on `net10.0`, next to 10.0.x packages and the .NET 10 shared framework. Issue #68 decided to stay on .NET 10; #3 tracks .NET 11.

## What I checked and found sound

- **Capture contract**: POST validation order and error codes, NUL removal, URL resolution (server and `web/lib/capture.js` use the same rule), tag rules in `TagRules.cs` and `web/lib/tags.js`, `CaptureQuery.Parse` (every `invalid-filter` case, empty values, page size), PATCH rules (absent fields, `updatedAt` only on a change, body checked before the lookup), reprocess body, the 401/403-first rule, the list item and full item shapes, `suggestedTags` only in the list item.
- **Pipeline contract**: skip of `captured` and `sweep` jobs on a final status, poison at the claim and on the last attempt, back-off, release on shutdown and on `blocked-quota`, lost-lease handling of complete, abandon, release and poison, sweep only on an empty queue, resume rules, artifacts stored only after `done`, the summary stored before the links step, config hash inputs.
- **PostgreSQL adapters**: atomic `INSERT … ON CONFLICT DO NOTHING`, row lock in `UpdateRowAsync`, separate column sets for user and pipeline updates, keyset paging with the row comparison, LIKE escaping, claim with `FOR UPDATE SKIP LOCKED`, lease token checks, `WHERE EXISTS` plus the foreign key catch in the content and step stores, cascade delete.
- **Migrations**: all 8 are additive (nullable columns, new tables, a data copy in the expand release). The previous release can run on the current schema.
- **Architecture rules**: `Squirrel.Core` and `Squirrel.Pipeline` reference no adapter or host. Only `Squirrel.Api` reads `x-ms-client-principal`. The allow-list matches `(provider, userId)` exactly.
- **Fetch**: the redirect loop with a check per hop, the SSRF guard at connect time, the one timeout over the body read, the size limit after decompression, NUL removal in `Decode`.
- **Web host**: the guard order (caller, origin, content type, size), the body size cap while reading, the same-origin redirect check, the health cache.
- **PWA**: the share is written to IndexedDB before the redirect, one sync at a time in the worker, `redirect: 'manual'` on every API call, the versioned shell cache with the `SHELL_FILES` test, the update flow (no `skipWaiting` at install, one reload, drafts flushed first), the watch batch rule from #112.
- **Extension**: one capture id per popup, the double-save guard, the shared files are byte-equal to `web/lib` (checked with `diff`).

Not checked: the Azure target beyond a read of the two adapters (parked, D47), the OAuth flows, Stryker results, `.github` workflows, `infra/`, and any run of the .NET tests.
