# Code quality review

> History note (D87): this document is a dated snapshot written when the base OS was Alpine. Alpine, `apk`, OpenRC and musl references below are history. The base OS is now Ubuntu 24.04 LTS (DESIGN.md D87).

- Date: 2026-12-05
- Commit reviewed: `c7225e6` (origin/main, detached checkout)
- Previous review: `docs/reviews/2026-12-03/code-quality.md` (CQ-1 to CQ-14)
- All `file:line` references point to the review checkout. "near" marks a line number that I did not read again after the first pass.

## Build and test results

| Command | Result |
|---|---|
| `dotnet build Squirrel.slnx` | Passed. 0 errors, 9 warnings (see CQ-12-19). |
| `dotnet test --filter "Backend!=Postgres&Backend!=AzureEmulators"` | Passed. 1223 tests: Core 531, Worker 372, Api.Web 178, Adapters 108, Api 34. |
| `npm test --prefix web` | Passed. 147 tests. |
| `npm test --prefix extension` | Passed. 27 tests. |

Not run: PostgreSQL and Azure emulator suites, Playwright e2e, Docker deploy tests, Stryker.

## Findings

| Id | Severity | Title | File:line | Status |
|---|---|---|---|---|
| CQ-12-01 | high | In-place Alpine upgrade runs with PostgreSQL live and has no restart or collation step | `deploy/proxmox/install/squirrel.sh:76-100` | new |
| CQ-12-02 | medium | The old release drives the update, so new hooks and install-only setup never reach existing guests | `deploy/proxmox/install/squirrel.sh:331-332` | new |
| CQ-12-03 | medium | Deploy integration tests run in no workflow | `.github/workflows/ci.yml:158` | new |
| CQ-12-04 | medium | Rollback tests assert only `/health`, not that the old release works on the new schema | `deploy/test/test-update-from-v0.1.0.sh:87` | new |
| CQ-12-05 | medium | Rollback to 0.11.0 leaves `media` jobs unclaimed and stops the sweep for all items | `src/Squirrel.Core/Pipeline/JobProcessor.cs:32,265` | new |
| CQ-12-06 | medium | The e2e mock API differs from the contract in search, counts, paging and errors | `web/e2e/mock-api.mjs:45,98,102,115,122` | new |
| CQ-12-07 | low | Poison on a lost lease: code and test contradict the pipeline contract | `src/Squirrel.Core/Pipeline/JobProcessor.cs:181` | new |
| CQ-12-08 | low | MCP tool parameter names differ from the contract | `src/Squirrel.Mcp/SquirrelTools.cs:20-28` | new |
| CQ-12-09 | low | Contract text and code differ in five small places | `docs/capture-contract.md:23,33,374` | new |
| CQ-12-10 | low | Shutdown sets the status back but leaves a stale `progress` | `src/Squirrel.Core/Pipeline/JobProcessor.cs:162-167` | new |
| CQ-12-11 | low | The attempts check runs before the final-status check and can fail a finished item | `src/Squirrel.Core/Pipeline/JobProcessor.cs:91-102` | new |
| CQ-12-12 | low | PATCH with a lone surrogate escape gives 500, not 400 | `src/Squirrel.Core/CapturePatch.cs:23,44` | new |
| CQ-12-13 | low | The "More" button stays hidden after a failed or superseded load | `web/list.js:224,232` | new |
| CQ-12-14 | low | `YouTubeMetadata.CanHandle` takes channel and playlist URLs and stops them | `src/Squirrel.Pipeline/YouTubeMetadata.cs:45,77` | new |
| CQ-12-15 | low | Duplicated Code: two process runners, two `Deny` methods, two `wait_healthy` functions | `src/Squirrel.Pipeline/ProcessClaudeCli.cs:32`, `YtDlpRunner.cs:49` | new |
| CQ-12-16 | low | Speculative Generality: the knowledge store has a schema and three implementations but no caller | `src/Squirrel.Adapters/AdapterServices.cs:35,47` | new |
| CQ-12-17 | low | The Azure target keeps pipeline and queue code that D47 says it does not use | `src/Squirrel.Adapters/CosmosCaptureStore.cs:87`, `src/Squirrel.Api/CaptureFunctions.cs:51` | new |
| CQ-12-18 | low | The PWA shows "Access tokens" on a host that has no token routes | `web/lib/page.js:156`, `web/lib/tokens.js:6` | new |
| CQ-12-19 | low | The build passes with 9 warnings and one dead parameter | `src/Squirrel.Pipeline/GitHubLinks.cs:186` | new |
| CQ-12-20 | low | The mutation plan has no job for `Squirrel.Mcp` | `.github/scripts/mutation-plan.sh:9-15` | new |
| CQ-12-21 | low | Three tests depend on real time | `tests/Squirrel.Worker.Tests/JobProcessorTests.cs:426` | new |
| CQ-12-22 | low | A failed PostgreSQL restart in `os-upgrade` leaves both services stopped | `deploy/proxmox/install/squirrel.sh:227,404` | new |
| CQ-12-23 | low | A failed update keeps the new tools and init scripts with the old release | `deploy/proxmox/install/squirrel.sh:183,358` | new |
| CQ-12-24 | low | `Microsoft.Extensions.*` 11.0.0 packages on `net10.0` | `src/Squirrel.Core/Squirrel.Core.csproj:8` | open-from-2026-12-03 (CQ-14) |
| CQ-12-25 | low | Small defects: stale `summary-title`, silent note cut, progress bar after 404 | see section | new |

---

### CQ-12-01 (high) In-place Alpine upgrade runs with PostgreSQL live and has no restart or collation step

**Evidence.** `ensure_alpine` (`deploy/proxmox/install/squirrel.sh:76`) changes the repositories and runs `apk upgrade --available` (line 86). PostgreSQL and both Squirrel services run during this step. `cmd_update` calls it through the `runtime` hook (line 331), then runs `migrate "$new"` (line 336) and restarts only the web and worker services. No line restarts PostgreSQL and no line runs `ALTER DATABASE ... REFRESH COLLATION VERSION` or a reindex. The nightly `cmd_os_upgrade` (line 404) has the same gap.

**Failure scenario.** The owner note `.factory/cos-handoff.md:193` records the v0.11.0 to v0.12.0 canary failure: the upgrade replaced ICU 76 with ICU 78, each new PostgreSQL connection failed, and a collation version mismatch followed. I did not reproduce this (unverified by run). The code on `c7225e6` still has the cause. The fix (#318) is not on main at this commit.

**Why the tests did not see it.** `deploy/test/test-install.sh:286-304` runs `squirrel.sh runtime` on a bare `alpine:3.23` container (line 292). The container has the package but no running database, no data and no services. `deploy/test/lxc-emulation.Dockerfile:3` is `FROM alpine:3.25`, so the main install and update test never crosses an Alpine release.

**Fix direction.** After an `apk upgrade` that changes `icu-libs` or the PostgreSQL package: stop the services, restart PostgreSQL, refresh the collation version, reindex, then continue. Do the same in `cmd_os_upgrade`.

**Test.** Install the previous released tag on the previous Alpine image with real data. Run the real `squirrel-update`. Assert a query with text ordering and a new capture both work.

### CQ-12-02 (medium) The old release drives the update, so new hooks and install-only setup never reach existing guests

**Evidence.** `squirrel-update` is the installed (old) script. v0.11.0 calls only `tools` and `runtime` of the new script (`git show v0.11.0:deploy/proxmox/install/squirrel.sh`, lines 290 and 292). The `media` hook is new in v0.12.0 (`squirrel.sh:332` on main). `ensure_media` (`squirrel.sh:203-216`) installs ffmpeg, quickjs and yt-dlp, writes the cron file and writes `YouTube__YtDlpPath`. Install-only code has the same limit: `write_env` writes `Worker__Lanes default,media` (`squirrel-install.sh:242`), and `setup_firewall` and `setup_cron` run only at install.

**Failure scenario.** A guest on v0.11.0 updates to main. The `media` hook does not run. The guest has no yt-dlp. When `YouTube:Enabled` is set, each YouTube item fails. The next update (from v0.12.0) repairs it, so the gap is one release wide for each new hook.

**Fix direction.** Let `runtime` call every later hook of its own script (one line: `ensure_media` at the end of `runtime`). Rule for the future: a new hook is also called from an old hook.

**Test.** `deploy/test/test-health-gate.sh` `update_case` asserts only the `tools` hook. Add one case that runs the update with the script of the previous released tag and asserts the yt-dlp path and the cron file.

### CQ-12-03 (medium) Deploy integration tests run in no workflow

**Evidence.** `.github/workflows/ci.yml:158` runs `test-health-gate.sh`, `test-onlink6.sh` and `test-no-password-in-argv.sh` only. `release.yml` only checks the tarball on Alpine. No workflow runs `deploy/test/test-install.sh` or `deploy/test/test-update-from-v0.1.0.sh`.

**Cost.** The only tests that do install, update and rollback on a guest run by hand. They can break with no signal.

**Probable example (unverified, by reading only).** The v0.1.0 `install_tools` copies `squirrel.sh`, `squirrel-install.sh` and the new init scripts, and never calls the `tools` hook. The new `squirrel-worker.initd:26` needs `/usr/local/lib/squirrel/squirrel-onlink6.sh` in `start_pre`. That file is not there after a v0.1.0 update, so the worker restart fails. v0.1.0 `restart_services` runs under `set -e`, so the update stops. `test-update-from-v0.1.0.sh` probably fails today.

**Fix direction.** Run both scripts in a nightly or release workflow job. Docker is available on the hosted runners.

**Test.** The workflow run is the test.

### CQ-12-04 (medium) Rollback tests assert only `/health`

**Evidence.** `deploy/test/test-update-from-v0.1.0.sh:87` rolls back and calls `healthy()` (line 26), which reads `/health` only. `deploy/test/test-install.sh:206` ("Rollback") uses V1 and V2 packages that hold the same code, so the schema is the same on both sides.

**Cost.** CLAUDE.md says: "Every release must keep working on the schema of the next release". No test checks this rule. An old release whose `INSERT` breaks on a new `NOT NULL` column passes the rollback test, because `/health` does not write.

**Fix direction.** After the rollback, send one capture (`POST /api/items`), read the list and wait for one pipeline step.

**Test.** That check, with the previous released tag as the rollback target.

### CQ-12-05 (medium) Rollback to 0.11.0 leaves `media` jobs unclaimed and stops the sweep

**Evidence.** On main, `WorkerOptions.Lanes` defaults to `default,media` (`src/Squirrel.Core/Pipeline/JobProcessor.cs:32`). `QueueLanes.For` puts each YouTube item in lane `media` (`src/Squirrel.Core/Contract.cs:239`, used in `CaptureService.cs:36,118`). In v0.11.0 the default is lane `default` only. Upgraded guests have no `Worker__Lanes` line (CQ-12-02). `Sweeper.SweepAsync` runs only when the queue is empty (`JobProcessor.cs:265`), and `IsEmptyAsync` counts every lane (`src/Squirrel.Adapters/Postgres/PostgresProcessingQueue.cs:57`).

**Failure scenario.** A user captures a YouTube URL on main. The owner runs `squirrel-rollback` to 0.11.0. No worker claims the `media` job. The queue is never empty. The sweep never runs, so stuck items of every source type stay stuck until the next update.

**Fix direction.** Smallest: make `IsEmptyAsync` take the worker's lanes, in the contract and in each adapter. A release note that names the limit is the alternative.

**Test.** Adapter suite: a job in a lane the worker does not serve does not block the sweep.

### CQ-12-06 (medium) The e2e mock API differs from the contract

**Evidence.** `web/e2e/mock-api.mjs`:

- Line 45: `q` matches `note`, `title` and `url` only. The contract also searches `displayTitle`, `summary` and tags.
- Line 98: each count facet applies all filters. The real host excludes the facet's own filter.
- Line 102: `continuationToken` is always `null`. The "More" path has no e2e cover (see CQ-12-13).
- Line 105: no validation. The mock never returns 400, 413 or 415 and checks no origin or content type.
- Line 115: reprocess returns `status: 'captured'` and never `invalid-from-step`.
- Line 122: PATCH always changes `updatedAt` and accepts each field.
- No `problem`, `progress` or `displayTitle` in the items.

**Cost.** The e2e suite passes against behavior the real host does not have. A PWA defect in paging, facet counts or error states cannot fail an e2e test.

**Fix direction.** `web/e2e/host.mjs` already starts the real host with the in-memory store. Run the list and capture specs against it. Keep the mock only for states the real host cannot produce on demand.

**Test.** The moved specs.

### CQ-12-07 (low) Poison on a lost lease: code and test contradict the pipeline contract

**Evidence.** `docs/pipeline-contract.md:96` says a lost lease on poison does not set the item to `failed`. `JobProcessor.PoisonAsync` marks the item failed first (`JobProcessor.cs:181`, comment "Fail the item first"). The test `A_poison_that_finds_the_lease_lost_still_fails_the_item_first` (`tests/Squirrel.Worker.Tests/JobProcessorTests.cs:369`) asserts the code.

**Cost.** The CQ-6 fix changed the code and not the contract. The rule "change the contract first" is broken. A reader of the contract expects the opposite behavior.

**Fix direction.** Change the contract sentence to the code's behavior and name the reason.

**Test.** None new.

### CQ-12-08 (low) MCP tool parameter names differ from the contract

**Evidence.** `docs/capture-contract.md:46` lists `tags`, `statuses` and `sourceTypes` for `search_items`. `docs/design/mcp-query-port.md:76` says the same. The code uses `tag`, `status` and `sourceType` (`src/Squirrel.Mcp/SquirrelTools.cs:20-28`). `untagged` and `pageSize` are strings in the code.

**Failure scenario.** A client written from the contract sends `tags`. The server ignores the unknown name and returns an unfiltered result with no error.

**Fix direction.** Change the contract table to the code's names and types.

**Test.** One test that reads the tool schema and compares the names with a fixed list.

### CQ-12-09 (low) Contract text and code differ in five small places

**Evidence.**

- `docs/capture-contract.md:374`: the PATCH request table has a `progress` row. PATCH does not accept `progress`.
- `docs/capture-contract.md:23`: `POST /api/tokens` lists no 400. The code returns `invalid-name` (`src/Squirrel.Core/AccessTokens.cs:138`).
- `docs/capture-contract.md:33`: the `/mcp` errors list 401 only. `src/Squirrel.Api.Web/McpSetup.cs:51` returns 429.
- `src/Squirrel.Core/CaptureEndpoints.cs:29`: the `invalid-body` message names "capture contract v3". The contract is v6.
- `src/Squirrel.Pipeline/PublicAddress.cs:12`: the `no-ipv4-address:` error prefix is not in the pipeline contract. The Claude markers "authentication" and "rate_limit" (`ClaudeCodeHeadless.cs:235`) are not in the contract list.

**Cost.** A client author gets a response the contract does not name.

**Fix direction.** Edit the contract for four items. Remove the version number from the message.

**Test.** None.

### CQ-12-10 (low) Shutdown sets the status back but leaves a stale `progress`

**Evidence.** `JobProcessor.StopAsync` (`JobProcessor.cs:162-167`) changes only `Status`. `Progress` stays. The contract (capture v3) says `progress` is null when no run is active. The test at `JobProcessorTests.cs:350` does not assert `progress`.

**Failure scenario.** The worker stops during `summarise`. The PWA shows a progress bar for an item that no worker runs, until the next claim.

**Fix direction.** Add `Progress = null` to the same `with` expression.

**Test.** One assert in the test at line 350.

### CQ-12-11 (low) The attempts check runs before the final-status check

**Evidence.** `JobProcessor.HandleAsync` checks `job.Attempts > options.MaxAttempts` at line 91 and poisons. The skip for an item in a final status follows at lines 97-102.

**Failure scenario.** A run finishes and sets `summarised`. The `Complete` call is lost on the last attempt. The next claim has too many attempts, so the worker marks a summarised item `failed`.

**Fix direction.** Swap the two blocks.

**Test.** One test: a summarised item and a job over the limit. Expect complete, not failed.

### CQ-12-12 (low) PATCH with a lone surrogate escape gives 500

**Evidence.** `CapturePatch.TryParse` catches `JsonException` only (`src/Squirrel.Core/CapturePatch.cs:23`). `property.Value.GetString()` (line 44) throws `InvalidOperationException` for `{"note":"x\ud83d"}`. I confirmed this with a probe program. `TagRules.FromJson` and `CaptureEndpoints.TryParseFromStep` use the same pattern. POST is not affected: it returns 400.

**Failure scenario.** A client cuts a note in the middle of an emoji and sends PATCH. The host returns 500. The PWA outbox treats 500 as "try again" (unverified for this path), so the item can retry without end.

**Fix direction.** Catch `InvalidOperationException` in the three places and return `invalid-body`.

**Test.** One endpoint test with that body.

### CQ-12-13 (low) The "More" button stays hidden after a failed or superseded load

**Evidence.** `web/list.js:224` hides `more` at the start of a load that is not a merge. The offline path (line 232), the `!res.ok` path and the `seq !== loadSeq` return do not show it again.

**Failure scenario.** The user presses "More" with no network. The button goes away. The user cannot get the next page without a reload. A sync merge during a "More" request drops that page.

**Fix direction.** Show the button again on each early return when a continuation token is known.

**Test.** One unit test with a failed fetch. The mock cannot test it today (CQ-12-06).

### CQ-12-14 (low) `YouTubeMetadata.CanHandle` takes channel and playlist URLs

**Evidence.** `CanHandle` accepts every item with source type `youtube` (`src/Squirrel.Pipeline/YouTubeMetadata.cs:45`). A URL with no video id stops with `needs-extractor` (line 77). The flag is off by default, so this is latent.

**Failure scenario.** With `YouTube:Enabled=true`, a channel URL ends in `needs-extractor`. Today the same URL gets a normal page summary.

**Fix direction.** Make `CanHandle` true only when the URL has a video id. The generic handler then takes the other URLs.

**Test.** One handler-selection test with a channel URL.

### CQ-12-15 (low) Duplicated Code

**Evidence.**

- `ProcessClaudeCli.RunAsync` (`src/Squirrel.Pipeline/ProcessClaudeCli.cs:32-103`) and `YtDlpRunner.RunAsync` (`src/Squirrel.Pipeline/YtDlpRunner.cs:49-110`) share the start, the environment filter, the timeout, the process-tree kill and the temp folder.
- `Deny` exists in `src/Squirrel.Core/CaptureEndpoints.cs:188` and `src/Squirrel.Core/AccessTokens.cs:158`.
- `wait_healthy` exists in `deploy/proxmox/install/squirrel.sh:238` and `squirrel-install.sh:259`.
- `PostgresStepStore.cs` maps a row to `CaptureStep` in three places.

**Cost.** The CQ-7 fix had to go in two runners. The CQ-8 fix had to go in two shell functions. The ffmpeg and whisper runners (#296) will be copies three and four.

**Fix direction.** Do nothing until the third runner. Then extract one `RunProcessAsync(startInfo, stdin, timeout)`. For the shell, `squirrel-install.sh` can source `squirrel.sh`.

**Test.** The current runner tests cover the extracted code.

### CQ-12-16 (low) Speculative Generality: the knowledge store has no caller

**Evidence.** `IKnowledgeStore` (`src/Squirrel.Core/KnowledgeStore.cs`, 121 lines), `InMemoryKnowledgeStore.cs` (358), `PostgresKnowledgeStore.cs` (323), `KnowledgeStoreContract.cs` (255) and migration `20261205142146_KnowledgeStore.cs` (227) exist. The only use is the registration in `src/Squirrel.Adapters/AdapterServices.cs:35,47`.

**Cost.** About 1280 lines with no user. The tables are now in production and under the expand/contract rule before the first feature reads them. Each schema correction now costs two releases. One shape risk is visible: knowledge rows carry an owner `(provider, user_id)`, and captures have no owner. `AddLinkAsync` checks that the item exists and does not check an owner.

**Fix direction.** None in code. Decide the owner question before the first caller ships.

**Test.** None.

### CQ-12-17 (low) The Azure target keeps pipeline and queue code that D47 excludes

**Evidence.** `CosmosCaptureStore.UpdatePipelineAsync` (`src/Squirrel.Adapters/CosmosCaptureStore.cs:87`) and pipeline fields in `ListFields` (lines 171-172). `StorageProcessingQueue.cs` has full lease, lane and poison code (`ClaimAsync` at line 36). The Functions host has `ReprocessCapture` (`src/Squirrel.Api/CaptureFunctions.cs:51`). No worker runs on Azure.

**Cost.** A reprocess on Azure puts a job in a queue that nobody reads. The PWA shows "Queued" until its timer ends. The emulator CI job tests queue behavior that no deployment uses.

**Fix direction.** Smallest: the Functions host returns 404 or 501 for reprocess, with a contract line. Delete the claim side of `StorageProcessingQueue` later.

**Test.** One Functions host test for the reprocess route.

### CQ-12-18 (low) The PWA shows "Access tokens" on a host with no token routes

**Evidence.** `renderAuthLink` always adds the "Access tokens" item (`web/lib/page.js:156`). The Functions host has no `/api/tokens` routes. `web/lib/tokens.js:6` does not set `redirect: 'manual'`, unlike the other API calls.

**Failure scenario.** An Azure user opens the page and gets a 404 or a login-page parse error.

**Fix direction.** Hide the item when the host does not announce the feature. The providers endpoint is a place for that flag.

**Test.** One unit test for `renderAuthLink`.

### CQ-12-19 (low) The build passes with 9 warnings

**Evidence.** `Directory.Build.props` has no `TreatWarningsAsErrors` and no analyzer setting. Warnings: CS9113 at `src/Squirrel.Pipeline/GitHubLinks.cs:186` (parameter `options` is never read), CS8631 six times and CS8602 once in `tests/Squirrel.Worker.Tests/ReadabilityExtractTests.cs` (109-150) and `InstagramCaptionExtractTests.cs` (37-38), CS0162 at `tests/Squirrel.Api.Web.Tests/WebHostTests.cs:277`.

**Cost.** A new nullable warning in product code does not stop a merge. The dead `options` parameter hides that `GitHubOptions` has no effect in that class.

**Fix direction.** Remove the 9 warnings, then set `TreatWarningsAsErrors` for `src/`.

**Test.** The build.

### CQ-12-20 (low) The mutation plan has no job for `Squirrel.Mcp`

**Evidence.** `.github/scripts/mutation-plan.sh:9-15` lists the jobs. The `api-web` line (12) uses a Stryker config that mutates `Squirrel.Api.Web.csproj` only. No line names `src/Squirrel.Mcp`.

**Cost.** The MCP tools and the untrusted-content envelope get no mutation score. That code is a trust boundary.

**Fix direction.** One more line in the plan and one Stryker config.

**Test.** The mutation run.

### CQ-12-21 (low) Three tests depend on real time

**Evidence.** `tests/Squirrel.Worker.Tests/JobProcessorTests.cs:426` (`Thread.Sleep(700)`, lease 300 ms, expects 3 to 8 renewals). `tests/Squirrel.Worker.Tests/YtDlpRunnerTests.cs:86` (`Task.Delay(3500)`. Commit 9432d79 already added slack once). `tests/Squirrel.Api.Web.Tests/LiveTests.cs:162` (`Task.Delay(300)`).

**Cost.** A slow CI runner fails the test with no code defect. The suite also pays about 5 seconds.

**Fix direction.** `JobProcessor` already takes a `TimeProvider` in other paths (unverified for renewal). Use a fake one. For the other two, wait on a signal, not on a delay.

**Test.** The same tests.

### CQ-12-22 (low) A failed PostgreSQL restart in `os-upgrade` leaves both services stopped

**Evidence.** `restart_postgresql_alone` (`deploy/proxmox/install/squirrel.sh:227`) stops the web and worker services, restarts PostgreSQL and starts them again. `cmd_os_upgrade` (line 404) runs under `set -e`. If `rc-service postgresql restart` fails, the script ends before the start lines and before the health message.

**Failure scenario.** The nightly cron job fails in the PostgreSQL restart. The site is down until the owner looks.

**Fix direction.** Start the services in a `trap` or after `|| true`, then report the failure.

**Test.** A case in `test-health-gate.sh` with a stub `rc-service` that fails for `postgresql`.

### CQ-12-23 (low) A failed update keeps the new tools and init scripts with the old release

**Evidence.** `cmd_update` runs `install_tools` (`squirrel.sh:183`) and the `runtime` hook before `migrate` and the health gate. On a failed gate it switches the release link back. It does not restore the old `squirrel.sh`, the old init scripts or the old OS packages. `cmd_rollback` (line 358) does not install the target release's tools.

**Failure scenario.** The new init script needs a file or a flag that the old release does not have. The switch back then fails to start the old release. Test V3 in `test-install.sh` uses the same scripts on both sides, so it cannot see this.

**Fix direction.** In the switch back, run the `tools` hook of the old release folder.

**Test.** A V3 variant where the two packages have different init scripts.

### CQ-12-24 (low) `Microsoft.Extensions.*` 11.0.0 on `net10.0` (open from CQ-14)

**Evidence.** `src/Squirrel.Core/Squirrel.Core.csproj:8`, `src/Squirrel.Adapters/Squirrel.Adapters.csproj:20`, `tests/Squirrel.Adapters.Tests/Squirrel.Adapters.Tests.csproj:21`.

**Cost.** The app ships a newer major of the extension libraries than its shared framework. It works today. It is a version mix that a framework service release can break.

**Fix direction.** Pin to the 10.0.x line, or move the target framework.

**Test.** The build and the suite.

### CQ-12-25 (low) Small defects

- **Stale `summary-title`.** When a new summary has no title, the old `summary-title` artifact stays (`src/Squirrel.Core/Pipeline/PipelineRunner.cs`, end of `ResumeIndexAsync`, near line 152). A later run with `fromStep: links` reads the old title. Fix: delete the artifact when the title is empty.
- **Silent note cut in the extension.** `buildBody` cuts the note with `trimmed.slice(0, NOTE_MAX)` (`extension/lib/capture.js`). The user gets no message. A cut in the middle of a surrogate pair gives the body of CQ-12-12. Fix: limit the input field with `maxlength`.
- **Progress bar after 404.** `pollOne` (`web/list.js`, near line 388) leaves the bar when the item is gone. Fix: remove the row on 404.
- **`LiveProgressHub`.** Sends to clients are sequential, so one slow client delays the others (`src/Squirrel.Api.Web/LiveProgress.cs`). Unverified under load.

---

## Security notes (one line each, for the security review)

- The MCP envelope does not wrap `steps[].result` fields (`description`, `author`, `keywords`), `steps[].error`, `problem.message` or `links[].title` (`src/Squirrel.Mcp/UntrustedContent.cs:17-58`).
- `FailureLimiter` keys on `RemoteIpAddress` (`src/Squirrel.Api.Web/McpSetup.cs:48`). Behind one proxy, 10 bad tokens block `/mcp` for all clients.
- The loopback `PublicAddressProxy` has no authentication.

## Status of the 2026-12-03 findings

| Id | Status | Evidence |
|---|---|---|
| CQ-1 | fixed | `web/lib/sync.js:47-56,73-91` (`patchLatest`). A narrow window stays, named in its `shortcut:` comment. |
| CQ-2 | fixed | `squirrel.sh`: `restart_services \|\| echo "warning..."` in update, rollback and os-upgrade. `deploy/test/test-health-gate.sh` `update_case` covers it. |
| CQ-3 | fixed | `CaptureValidator.Truncate` in `InstagramCaptionExtract.cs:50`, `ReadabilityExtract.cs` (`Clip`), `PipelineRunner.DisplayTitleFor`, `ClaudeCodeHeadless` (`CleanSummary`, `CleanTitle`, `Clip`). Tests: `ClaudeCodeHeadlessTests.cs:102,163,270`. The raw cuts that stay go to JSON or stdin only (`Contract.cs:71`, `ClaudeCodeHeadless.cs:166`). |
| CQ-4 | fixed | `web/list.js` `applyItem` calls `syncHeading` and replaces the links (near lines 500-512). |
| CQ-5 | fixed | `PipelineRunner.ResumeIndexAsync` returns 0 when `item.Summary` is null and `summarise` is before the start (near line 152). |
| CQ-6 | fixed in code | The item is marked failed first (`JobProcessor.cs:181`). The contract was not changed: CQ-12-07. |
| CQ-7 | fixed | `ProcessClaudeCli.cs:73`: `Task.WhenAll(stdout, stderr).WaitAsync(limit.Token)`. A probe with a CLI that never reads stdin gave a timeout after 3.3 s. |
| CQ-8 | fixed | `wait_healthy` uses a strict comparison (`squirrel.sh`, near line 240). Test: "beat in the restart second fails". The copy in `squirrel-install.sh:259`: unverified. |
| CQ-9 | fixed | `GitHubLinks.cs`: `MaxCaptionRepos = 2`, `MaxPossessiveLookups = 2`. The contract text agrees. |
| CQ-10 | fixed | `extension/lib/capture.js`: 413 and 415 are "rejected" (`rejectedStatus`). `extension/popup.js` `sendPending` uses it. |
| CQ-11 | fixed in the suite | `tests/Squirrel.Adapters.Tests/CaptureStoreContract.cs:378-381` (CAFÉ). The install test does not check the guest database locale (unverified). |
| CQ-12 | fixed | `GenericHttpFetch.cs` `EncodingFor` catches `NotSupportedException`. |
| CQ-13 | fixed | `web/list.js` `loadSeq` and merge (near lines 217-262). The part that stays is CQ-12-13. |
| CQ-14 | part open | The comment defects are fixed. The 11.0.0 packages stay: CQ-12-24. |

## Checked and found sound

PostgreSQL queue lease SQL. Keyset paging. Read-code parity of the in-memory and PostgreSQL stores. The three `20261205*` migrations are additive. Fetch redirects and timeouts. Web host request guards. `sync.js` states. The extension's shared files are byte-equal to `web/`. `deploy/proxmox/ct/squirrel.sh`.

## Not checked

`infra/`, `site/`, `scripts/`. The pages, deploy and mutation workflows in detail. `CosmosCaptureStore` and `StorageProcessingQueue` internals. `tag-editor.js`, `update.js`, `sw-rules.js`, `options.js`. Most test files. The OAuth flows in `SquirrelAuth`. Stryker results. The PostgreSQL and emulator suites, e2e and Docker deploy tests did not run.
