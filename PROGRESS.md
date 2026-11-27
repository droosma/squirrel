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
| P5 | Azure: resource group, SWA Free, Cosmos, Storage, GitHub repo + deploy, owner role invite | main | in progress (approved 2026-11-27) | phone share lands in Cosmos + queue; second account gets 403 |

## Rules for this run

- The user approved the first commit and push (2026-11-27). First commit 3a986c5 is on `main` in the private repo https://github.com/droosma/squirrel. CI (build and test) passed.
- No Azure resources until the user approves P5.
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
