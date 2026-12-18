# Update 2026-12-05 09:30
- 235: verified commits restored by cherry-pick (df8032c, 105f77b on a729236); backup branch `backup/235-verified`. Worker started by hand from `dispatch --print` in herdr pane w5:p4H; PR #244 open, watching.
- 237: staged patch (.factory/237-staged.patch) re-applied in slot-2 on a729236; worker in herdr pane w5:p4J.
- Old dirty 235 rework kept in .factory/235-dirty-2259.patch (not used).
- Filed #245 (dispatch resets unpushed verified commits), #246 (--print makes --relaunch a silent no-op).
- Warning on every command: legacy .git/factory/state.json not imported (missing field `handle`). New state in .factory/local/factory.db works.
- Backup check done 10:38: cron works (hourly runs logged), but pve-dev is powered off every night before 02:00 (boots: Dec 2 10:05-22:23, Dec 3 17:37-22:50, Dec 4 08:07-Dec 5 00:00). The daily job never gets a chance. Not a squirrel bug; no issue filed. Busybox crond does not catch up missed jobs. Owner 2026-12-05: ignore backups on the dev machine; data loss there is fine. Drop the backup check.
- #237 merged (PR #247) 09:36; #235 merged (PR #244) 10:47; panes closed.
- #236 claimed and dispatched 10:48 (normal dispatch) to slot-1; pane wG:p2J landed in the tatl workspace (#221).
- #236 merged (PR #248) ~11:10. #238 claimed and dispatched to slot-1, pane wG:p2N (tatl workspace, #221).
- #238 merged (PR #249) ~11:28 (header matched board 2). #239 dispatched to slot-1, pane wG:p2P.
- Owner asked 11:25: release v0.10.0 now (cards+header+API+update bar) or wait for 240. No answer yet.
- #239 PR #250: watch ready, but proof showed default-blue checkboxes and the mobile panel Show heading colliding with the list. Held; relaunched fix pass in pane wG:p2S.
- #239 fix verified in new proof; merged (PR #250) ~11:57. #240 dispatched to slot-1, pane wG:p2T.
- #240 PR #251: open layout matches board 3; collapsed layout wraps the ... menu onto its own line. Held. Relaunch was no-op (worker_active), so the fix request was queued in pane wG:p2T.
- #240 fix verified (menu top-right, date wraps); merged (PR #251) ~12:35. All 8 design-file tasks merged.
- v0.10.0 notes #252 merged (PR #253, 58dc05a). Tag v0.10.0 pushed; release.yml run 47514776261 succeeded. Potato: squirrel-update --version v0.10.0 passed, no migrations; squirrel-status 0.10.0 (previous 0.9.0), all checks healthy.
- CoS light/dark check of main at 390/1280px vs boards 2/3: gaps -> plan .factory/plans/design-polish.toml: #254 untitled rows, #255 problem reason API (contract v5), #256 problem line PWA (after 255), #257 small polish (after 254). 254 slot-2 pane wG:p31, 255 slot-3 pane w5:p4K.
- Screenshot script for main: /tmp/claude-1000/s/713896273685/scratchpad/shots.mjs (needs NODE_OPTIONS=--experimental-websocket and a worktree of origin/main).
- #255 merged (PR #258, D65 problem is read-time, no column); #254 merged (PR #259). Shepherd merges one PR per run: run it again.
- 256 dispatched slot-1 pane wG:p32; 257 slot-3 pane w5:p4M (started before #254 merged; told to rebase).
- #257 merged (PR #260), #256 merged (PR #261). Plan design-polish done.
- v0.10.1 notes #262 merged (PR #263, fc5e366). Tag v0.10.1 pushed; release.yml run 47518456132 succeeded. Potato: v0.10.1 (previous 0.10.0), no migrations, healthy.
- #264 merged (PR #266, D66 IPv4-only worker; nft ruleset checked with nft -c on 9101).
- #265 BLOCKED 13:09 (v0.10.0 JobProcessor.LastError reads jsonb steps). CoS decision: 3-step contract: this release stops READING (LastError from step store), keeps writing; next release stops writing; then drop. Sent 13:13.
- Plan dogfood-2: #268 quota cards without Retry (slot-2 pane w5:p4Q), #269 MCP design note for #18 (slot-1 pane wG:p39). After 269: CoS decides and plans the MCP build.
- Merged: #265 (PR #267, stop reading jsonb), #269 (PR #270, docs/design/mcp-query-port.md), #268 (PR #271).
- MCP: CoS accepted all note recommendations. Plan .factory/plans/mcp-query-port.toml: #273 contract v6 -> #274 tokens -> #275 /mcp -> #276 envelope -> #277 docs; plus #278 search q covers summary+tags (gap G1).
- v0.11.0 notes #272 merged (PR #279, c0c95d2); tag v0.11.0 pushed; release run 47520815636 succeeded. Potato: v0.11.0 (previous 0.10.1), no migrations, healthy; nft table squirrel_worker6 loaded, squirrel_onlink gone; as squirrel-worker curl -4 = 200, curl -6 = connect refused (exit 7). #273 merged (PR #280: contract v6, D67-D69).
- Merged: #278 search summary+tags (PR #281), #282 stop writing jsonb (PR #283, migration adds default only).
- Running: 274 token store slot-1 wG:p3D (PR #284, migration CreateTable only), 285 YouTube design note slot-2 wG:p3G, 286 .NET 11 research slot-3 w5:p4V (plan dogfood-3.toml).
- #286 merged (PR #287, docs/research/dotnet11-2026-12.md): stay on .NET 10 LTS. CoS verified Alpine 3.23 community EOL 2026-05-01 -> #289 move guests/CI to Alpine 3.25 (plan alpine-325.toml), p1.
- #274 PR #284 held: light-only proof; fix pass for dark shots in pane wG:p3J. Shepherd blocked meanwhile (#45). #288 (YouTube note) and #290 (Alpine 3.25, reviewed: stepwise 3.23->3.24->3.25, pg18 kept) ready.
- YouTube plan applied: #291-#296 (.factory/plans/youtube-adapter.toml), CoS accepted all recommendations; whisper small; lane A.
- v0.12.0 release: CANARY guest 9150 (3.23 + v0.11.0 -> v0.12.0) before potato.
- Next release v0.12.0 after the MCP chain through #276. #23 step 4 (drop) after that release is on potato.
- Tick now scans worker panes for BLOCKED first (owner saw a blocked worker before the tick noticed).
- CoS decisions (owner rule): S2 -> IPv4-only worker (#264, slot-2 pane wG:p36); #23 -> stop writing jsonb, keep column (#265, slot-3 pane w5:p4P). Plan .factory/plans/dogfood-1.toml. Release v0.11.0 after both.
- Tick: CronCreate job (see latest).
- Tick: CronCreate job 2dfd42f1 every 5 min (session-only).

# Chief of Staff handoff, 2026-12-04 (22:35)

Factory CLI: `PATH=$HOME/.cargo/bin:$PATH factory ... --json 2>/dev/null` (logs go to stderr). The .NET SDK is in `~/.dotnet`.
Factory binary rebuilt 2026-12-04 from ~/vibecode/xms-factory main (0.1.2, 8809189): has `factory report`. Do not use --auto-update (it targets the squirrel repo, #219).
Workers report DONE/BLOCKED to the factory log. Event watcher script: /tmp/claude-1000/s/699252303458/scratchpad/factory-events.sh (run it with Monitor, 30 min, re-arm). No tick or monitor runs now.
WIP limit 3. Pool: slots 1-3. Local main: 04a307a (v0.9.0); origin/main has #242 and #243 on top. `apm.lock.yaml` has an unrelated local change (not mine).

## Owner rules (2026-12-03/04)
- 2026-12-05: Do not ask the owner for decisions such as plan approval or release timing. If it makes sense, do it. We are dog-fooding: keep working on what needs improving and on the owner's suggestions.
- Do not ask to continue: dispatch, merge, refill and clean up without asking.
- Still ask: real design choices, and approval of each plan dry run before `factory plan apply` (factory-design skill, section 5).
- Clean up finished workers and their herdr panes without asking.

## Done since the last handoff
- Review-fix plan `.factory/plans/review-2026-12-03.toml` -> #170-#181, all merged (PRs #183-#187, #195, #197-#199, #202-#204).
- Live progress plan `.factory/plans/live-progress.toml` -> #189 (progress field, D61, PR #194), #190 (WebSocket /api/live, PR #196), #191 (PWA step bar, PR #201). All merged.
- #98 (CI artifact retention, PR #168), #159 (aarch64 browser for proof, PR #169). Merged.
- PR #204 also excluded CosmosCaptureStore.cs from adapter mutation (the mutation job filters out emulator tests). Accepted; owner informed.

## Release v0.6.0: done
- #205 release notes merged as PR #206. Tag v0.6.0 pushed on f20fa5d (bypassed tag-creation rule, owner is admin).
- release.yml run 47348062034 succeeded: both server tarballs, extension zip, sha256 and sigstore files.
- Potato (guest 9101): squirrel-update --version v0.6.0 passed. Use the full path /usr/local/bin/squirrel-update with pct exec (PATH lacks /usr/local/bin).
  Migration 20261203214425_ItemProgress applied. Health gate (#103) ran and passed. squirrel-status: 0.6.0 (previous 0.5.0), all checks healthy.
- Owner's Nginx Proxy Manager already has Websockets Support on, so /api/live needs no proxy change.

## Release v0.7.0: done
- #207 (bar style, PR #209), #208 (Claude display title D62, PR #210), #211 (tone chips, PR #217), #213 (squirrel art module, no caller yet, PR #216), notes #218 (PR #220).
- Tag v0.7.0 on 4aea449; release.yml run 47358561395 succeeded (9 assets).
- Potato: squirrel-update --version v0.7.0 passed, no migrations; squirrel-status 0.7.0 (previous 0.6.0), all checks healthy.
- Owner told: reprocess old items from "summarise" for the new titles.

## Release v0.8.0: done (squirrel design)
- Plan .factory/plans/squirrel-design.toml: #211 (PR #217) and #213 (PR #216) shipped in v0.7.0; #212 Fraunces (PR #222), #214 list squirrel + segmented bar (PR #223), #215 welcome/share pages (PR #224) in v0.8.0. Light and dark proof checked for all.
- Notes #226 (PR #227). Tag v0.8.0 on 317f7d1; release.yml run 47387588376 succeeded (9 assets).
- Potato: squirrel-update --version v0.8.0 passed, no migrations; squirrel-status 0.8.0 (previous 0.7.0), all checks healthy.
- Design canvas: https://claude.ai/artifact/J4znr7e5rJgdXLPThHMz4r (owned by the previous claude.ai account; not visible from the current one).

## Release v0.9.0: done (list layout)
- #228 compact rows + overflow menu + Retry (PR #230), #229 Filters panel + small tag pills (PR #231), notes #232 (PR #233). Proof checked against .factory/design/Home.dc.html.
- Tag v0.9.0 on 04a307a; release.yml run 47418629368 succeeded (9 assets).
- Potato: squirrel-update --version v0.9.0 passed, no migrations; squirrel-status 0.9.0 (previous 0.8.0), all checks healthy.
- The owner's "other fixes" question was meant for another chat: nothing open.
No tick or monitor runs.

## In flight: owner design file (plan .factory/plans/design-file.toml), stopped at owner request 22:35
Source: docs/Squirrel the burying squirrel.html (untracked; 5 boards). Board renders: proof/234-contract-v4-boards (raw.githubusercontent.com/droosma/squirrel/proof/234-contract-v4-boards/234-board-<1..5>.png).
Owner decisions: full desktop pane (multi-select + counts, API v4); keep the '...' row menu; KEEP the capture date; "Saved · N links" = server total; update behaviour option C.
| # | Task | State |
|---|---|---|
| 234 | contract v4 + D64 | merged (PR #242) |
| 241 | update bar, D44 changed (option C) | merged (PR #243). Not released yet. |
| 235 | several status/sourceType values | claimed, session released. Branch factory/235-feat-api-list-filter-accept-several-stat has 2 commits (fd8d0de, a1ff307), LOCAL ONLY, verify passed at a1ff307 (phase was "verified"). Next: dispatch 235 --relaunch so the worker submits. |
| 237 | list cards | claimed, session released. slot-2 worktree has STAGED, UNCOMMITTED changes (web/list.js, web/lib/row-rules.js, web/tests/row-rules.test.js, web/e2e/pwa.e2e.mjs). The CoS WIP commit was denied by the permission classifier. Do not dispatch another issue into slot-2 before 237 resumes there, or the reset loses this work. |
| 236 | /api/captures/counts | blocked by 235 |
| 238 | header + search row + N links | blocked by 236, 237 |
| 239 | filter checkbox groups with counts | blocked by 238 |
| 240 | desktop layout | blocked by 239 |
After all 8: release v0.10.0 (new release-0.10.0.toml notes task), then update potato.
Flaky test seen twice under parallel verify load: FetchAddressTests.A_mixed_answer_connects_only_to_an_allowed_address (timeout; passes alone). File it if it fails again.

## Next
1. Backup check: before today the newest backup was 2026-12-02 13:01 and /var/log/squirrel/backup.log did not exist, so the 02:00 daily job left no trace on Dec 3 and Dec 4. crond had restarted around 08:09 on Dec 4. A manual squirrel-backup ran at 14:57 (squirrel-20261204-145738.dump). On Dec 5, check that backup.log exists and a 02:00 dump was written. If not, file a bug (deploy: daily backup does not run).
2. Confirm /api/live in a browser: Network > WS shows 101 on the list page.

## Waiting on the owner
- Graph Q1: keep (a) "a repo is an item" or change to (b) separate nodes/edges tables (docs/reviews/2026-12-03/design-and-plans.md). Q2-Q4 wait.
- S2 (IPv6 fence gaps, security.md): IPv4-only worker, or extra-prefix setting plus periodic refresh.
- #23 (drop jsonb steps): the code still writes both shapes; the next step is "stop writing jsonb", not the drop.
- Reprocess the 3 Instagram items without display_title (d825f9ff, 24d269bc, f2f0f304) from "extract".
- #106 extension origin message: owner check in a real browser.

## Known factory bugs seen today (workarounds)
- #221 workers launch into other projects' herdr workspaces (tab search is global). Find squirrel panes by cwd, not by workspace.
- #219 skills ahead of the binary; update check targets the wrong repo.
- #225 watch says ready before CI registers checks; report --done can come too early. Re-check watch before merging.
- #87 shepherd --dispatch-fixes starts a 2nd worker in an active worktree: close the older pane.
- #39 relaunch leaves the old pane open: close it.
- #45 shepherd cannot skip one PR: hold the real run while any PR lacks proof.
- #193 factory submit does not replace an existing PR body: tell the worker to use `gh pr edit <N> --body-file`.
- #192 workers do not know the proof upload path: proof/<issue>-<slug> orphan branch + raw.githubusercontent.com link.
- #200 e2e Chrome leaks after aborted runs (freed 3.2 GB on 2026-12-04). Check `pgrep -f squirrel-e2e` with parent /init.
- #182 VCS_FAILED without detail: retry once. #188 plan fields type/scope rejected by the CLI. #153 select lists shelved #3 first.

## Memory
freerange and tatl run their own workers on this machine (about 3.7 GB on 2026-12-04). Do not touch them.

## 2026-12-05 14:25 tick
- PR #284 dark proof checked (390/1280: secret, list, revoked): OK. No longer held; waits only on CI after the input-colour fix.
- Merged #288 (YouTube note) and #290 (Alpine 3.25, D70).
- Dispatched #291 (yt-1 contract) in pane wG:p3P, slot-2. Slot-3 kept for #275 once #284 merges.

## 2026-12-05 14:35 tick
- #291 merged as PR #297 (contract + D71-D77, Risks section). Nit for later: D73 says "whisper.cpp not in Alpine 3.23"; target is 3.25 (D70).
- Dispatched #292 (yt-2 install, pane wG:p3R slot-2; issue comment: no pve-dev access, prove in CI/emulation; CoS runs squirrel-media-selftest on canary) and #295 (yt-5 lane, pane wG:p3S slot-3).
- #284 waits on CI (mutation adapters/api-web, install check, web tests). When merged: #275 into slot-1.

## 2026-12-05 15:00 tick
- Merged #284 (#274 tokens) and #298 (#295 media lane). #275 MCP endpoint is PR #299 (slot-1, pane wG:p3V).
- Plans applied: release-0.12.0.toml -> #300 (dispatch ONLY after #299 merges; tokens need /mcp). ci-minutes-knowledge.toml -> #302 (CI minutes, dispatched pane wG:p3Y slot-3) and #303 (knowledge-graph design note, next free slot after #300).
- Owner 2026-12-05: end goal is a knowledge graph of interests (items distilled into topics, research, digest). FreeRange podcast example. #303 is the design note; owner decides on the note.
- Owner: Actions minutes run out. Repo is PUBLIC with standard runners (normally free); billing API needs `gh auth refresh -s user` to see what uses the minutes.

## 2026-12-05 15:05
- PR #301 (#292) sent back: pve-dev host CPU is i5-3210M (Ivy Bridge, no AVX2/FMA); x64 whisper built with AVX2 would SIGILL. Also make squirrel-update install the media packages on existing guests. Worker pane wG:p3Z.
- PR #299 (#275) reviewed OK (bearer only, allow-list, failed-token limit, 3 read-only tools). Order changed: #276 envelope before #300 release notes, so v0.12.0 ships /mcp with the envelope.
- #302 CI minutes is PR #304. Repo is public: not urgent.

## 2026-12-05 15:15 tick
- Merged #299 (#275 /mcp), #301 (#292 yt-dlp/whisper, Ivy Bridge build + ensure_media in update), #304 (#302 CI minutes, D78).
- Dispatched #276 envelope (wG:p30 slot-1), #293 yt-3 handler+proxy (wG:p42 slot-2), #303 knowledge-graph note (wG:p43 slot-3).
- First #303 dispatch got TAB_UNAVAILABLE (tab wG:p3W had 4 panes); retry worked.
- Next: #300 release notes after #276 merges.

## 2026-12-05 15:30 tick
- Merged #307 (#303 knowledge-graph note, docs/design/knowledge-graph.md). Recs: plain PostgreSQL tables (no pgvector/AGE: Alpine pgvector needs PG19, AGE unpackaged), note->summary, one `distil` step, lane `knowledge`, proposals for new topics and entity merges, incremental digests, backfill capped per day, research from owner-tapped questions, podcast extractor like YouTube, MCP list_topics/get_topic/search_knowledge. 7-task build plan in section 11.
- kg-1 (note into summary) applied as #308, dispatched wG:p45 slot-3. kg-2..7 wait for the owner's reaction; queue after v0.12.0 if no objection.
- Security check (owner asked): paste about public-repo risks verified correct (unlabeled_is_task, skip-permissions workers, shepherd counts review threads of any author). gitleaks: 0 real secrets. Public: squirrel.roosma.me + LAN IPs in issues #5/#6/#71 and docs/research/android-browser-install.md. Offered: unlabeled_is_task=false, 6-month collaborators-only interaction limit, factory author-check suggestion. Waiting for owner yes.

## 2026-12-05 15:40 tick
- Merged #309 (#308 kg-1: note into summary, D79). Checked: config hash is only stored, a version bump does not re-run items.
- kg-2 applied as #310 (knowledge store port + adapters, additive tables), dispatched wG:p47 slot-3 to keep the slot full. kg-3..7 still wait for owner reaction.

## 2026-12-05 15:50 tick
- Merged #305 (#276 envelope, D69). Gap filed as #312 (wrap step errors + suggested tags).
- #300 release notes dispatched (wG:p49 slot-1) with an issue comment listing the new lines (envelope, D79, #292 tools, D78, #310 if merged).
- #310 kg-2 is PR #311 (worker fixing Core mutation score). #293 is PR #306 (last CI check).
- Next free slots: #277 MCP docs, #312, #294 after #293.

## 2026-12-05 16:00 tick
- PR #306 (#293) sent back (pane wG:p4B): add YouTube:Enabled (default false; register YouTubeMetadata only when true, else youtube regresses: no html for Readability), and write YouTube__YtDlpPath=/usr/local/lib/squirrel/ytdlp/yt-dlp in install + update. Proxy fence itself OK.
- PR #313 (#300 notes) sent back (pane wG:p4C): add #276 envelope, #308 D79, #292 media tools, #302 D78, and #310 knowledge tables (typed into pane).
- PR #311 (#310 kg-2, D80) reviewed OK (additive, owner-scoped, no Cosmos) but NOT merged yet: dry run still shows #306 would_merge (fix worker not pushed). Do NOT run the real shepherd while #306 is would_merge without its fix.

## 2026-12-05 16:10 public-repo guard
- Owner applied (and CoS re-applied, same values): interaction limit collaborators_only until 2027-06-05; fork PR approval all_external_contributors; main protection (required: build & test (.NET), test (web + extension); no force push, no delete; admins not enforced).
- Step 3: PR #314 sets unlabeled_is_task = false (worktree ../squirrel-guard, branch chore/public-repo-factory-guard). Not a factory PR: the owner merges it. After merge, remove the worktree. #23 step 4 needs a plan task (it loses select eligibility).
- Still open: factory author check (review threads and issues from non-collaborators) -> file with factory suggest / xms-factory.

## 2026-12-05 16:20 tick
- Merged #311 (#310 kg-2, D80). #313 notes sent back once more for the knowledge-tables line (pane wG:p4C).
- #306 fix pushed (YouTube:Enabled, YouTube__YtDlpPath); worker fixing a process-tree kill test (pane wG:p4B). Re-review diff before merge.
- #312 envelope gap dispatched (wG:p4F slot-3). #277 MCP docs waits for #313 (CHANGELOG conflict).

## 2026-12-05 16:30 v0.12.0
- Owner merged #314 (unlabeled_is_task=false); worktree removed. Suggestion #315 filed (factory author check).
- Merged #313 notes. Tagged v0.12.0 on 927298d (two commands; GitHub said a tag-creation rule was bypassed with admin rights). release.yml run 47532674993 watched in background.
- #277 MCP docs dispatched (wG:p4H slot-1). #312 is PR #316. #306 waits on CI.
- Canary plan: export var_ctid=9150 AFTER sourcing /root/squirrel-dev.env (the env sets var_ctid!), var_hostname=squirrel-canary, var_net=dhcp, var_backup=no, var_ram=1536 (potato has 1536 MB, not 4096: whisper small peak 891 MiB may not fit — record it).

## 2026-12-05 17:00 CANARY FAILED -> v0.12.1
- v0.12.0 released fine, but canary 9150 (v0.11.0 -> v0.12.0) failed: (1) Alpine upgrade swaps ICU 76->78 while the old postmaster keeps libicu 76 mapped: every NEW connection fails (en-001-x-icu U_FILE_ACCESS_ERROR); (2) after restart: collation version mismatch 153.128 -> 153.136 (needs REINDEX + REFRESH COLLATION VERSION); (3) the v0.11.0 cmd_update calls only `tools` + `runtime` of the new script, never `media` -> no ffmpeg/quickjs/yt-dlp.
- Actions: v0.12.0 marked pre-release with a "Do not install" note; v0.11.0 set as latest again. Potato untouched (v0.11.0). Canary 9150 destroyed.
- Fix: #318 (p0, pane wG:p4N slot-2): restart PG + collation refresh in ensure_alpine and nightly os-upgrade, media inside `runtime`, test that reproduces the canary, CHANGELOG 0.12.1. Then tag v0.12.1, fresh canary 9150 (v0.11.0 -> v0.12.1), then potato.
- Also noted: potato has 1536 MB RAM (design notes assumed 4096); whisper small peak 891 MiB in the worker's container test.

## 2026-12-05 17:10 Fable review pass (owner asked)
- Two background Fable agents review origin/main c7225e6 (worktree /tmp/claude-1000/s/713896273685/scratchpad/review-main): security -> docs/reviews/2026-12-05/security.md, code quality -> docs/reviews/2026-12-05/code-quality.md. Then: verify the top findings, turn them into factory plan tasks (p0/p1 first), remove the review worktree.

## 2026-12-05 17:40 Fable reviews done
- Reports: docs/reviews/2026-12-05/security.md (6 findings, no critical/high; S1-S3 of 12-03 fixed except S1 remainder) and code-quality.md (25 findings; CQ-12-01/02 = #318).
- Plans: review-2026-12-05-cq.toml -> #320 sweep lanes (p1), #321 pipeline/API fixes (p2), #322 PWA mock+UI (p2), #323 deploy tests (p1, AFTER #318 merges), #324 cleanup (p3). review-2026-12-05-sec.toml -> #325 extract time limit (p1), #326 low findings (p2), #327 child secrets (p3).
- Merged #316 (#312) and #319 (#294, behind YouTube:Enabled). #296 has a CoS comment: set whisper/ffmpeg/model/temp paths on the guest; RAM 1536 MB; enable only after canary numbers.
- Running: #318 (wG:p4N slot-2), #325 (wG:p4R slot-1), #320 (wG:p4S slot-3).
- The review docs are untracked in docs/reviews/2026-12-05/: commit them with the next docs PR (or a small factory task).

## 2026-12-05 18:10 tick
- Merged #328 (#325 extract limits SEC-12-01), #329 (#320 sweep lanes), #330 (#318 v0.12.1 update fix: PG restart + collation refresh + media in runtime; test reproduces canary).
- #331 v0.12.1 notes (p0, wG:p4Y slot-1): move Unreleased into 0.12.1, add SEC-12-01, #312, YouTube handlers off by default. Tag v0.12.1 right after it merges.
- Dispatched #323 deploy tests (wG:p4Z slot-2) and #326 security lows (wG:p40 slot-3). If they merge before #331, #331 must also list them.

## 2026-12-05 18:25 v0.12.1 tagged
- Merged #332 (#331 notes). Tagged v0.12.1 on a74950c (two commands). Background job bniemsnl7: release watch -> canary 9150 install v0.11.0 -> update v0.12.1 -> checks (logs scratchpad canary2-*.log).
- #321 dispatched (wG:p51 slot-1). #323 is PR #333 (shellcheck fix), #326 is PR #334.

## 2026-12-05 18:50 v0.12.1 canary PASSED
- 9150: v0.11.0 -> v0.12.1 exit 0, healthy, Alpine 3.25.0, PG restarted, collations refreshed (postgres, template1, squirrel; template0 has NULL version and no connections: not a real mismatch), new psql OK, ffmpeg/quickjs/gnupg, yt-dlp 2026.11.23, YtDlpPath line 1.
- Potato update to v0.12.1 running in background (bv2mg4k1r, log scratchpad potato-update.log). Next: squirrel-media-selftest on 9150 -> comment #296, destroy 9150, mark v0.12.1 latest.
- Merged #333 (#323 deploy tests + release gate). #322 dispatched (wG:p53 slot-2).

## 2026-12-05 16:55 media self-test, new tasks
- v0.12.1 media self-test on canary 9150: yt-dlp, ffmpeg, quickjs, captions, model download OK. whisper-cli SIGILL. Cause: BMI2 (sarx/shlx/rorx/shrx) and lzcnt in ggml code; host has only sse4_2/popcnt/avx/f16c. Comment posted on #296.
- Planned #337 (whisper Ivy Bridge build + full instruction check, p1, plan whisper-bmi2.toml) and #338 (#23 step 4a: unmap captures.steps, keep column; the drop is step 4b one release later, because v0.12.1 still maps the column). Plan jsonb-step4a.toml.
- Canary 9150 kept to rerun the self-test with the #337 binary. Destroy it after.
- Tick cron recreated as 38f4b89c.

## 2026-12-05 17:00 tick
- Merged PR #334 (#326 security lows) and PR #336 (#322 PWA mock + UI). Proof checked: light and dark, 390 and 1280.
- Dispatched #337 (whisper Ivy Bridge, slot-2, pane wG:p57) and #338 (unmap jsonb steps, slot-3, pane w5:p4Y). #321 (PR #335) waits on mutation.
- Next queue: #324, #327, docs task for docs/reviews/2026-12-05, kg-3 plan. Release notes later: #333, #334, #335, #336, #337, #338.

## 2026-12-05 17:05 tick
- Merged PR #335 (#321). Its only UI change removes the progress bar when an item returns 404; screenshot absence explained and accepted.
- Dispatched #324 (cleanup, slot-1). Running: #337 (implementing), #338 (PR #339, waits on mutation), #324.

## 2026-12-05 17:10 tick
- Merged PR #339 (#338, #23 step 4a): empty migration, captures.steps kept with default, EF ignores Steps. Step 4b (drop) may be planned once the release with #338 is on potato. Note: Core got a private EF-binding constructor on CaptureItem (minor smell, accepted).
- Claimed #327; dispatch running in the background (slow).

## 2026-12-05 17:20 tick
- No session change (#324, #327, #337 implementing).
- Planned #340 (kg-3 distil step, p1; uses FindEntityCandidates prefix match per D81, no pg_trgm) and #341 (commit the 2026-12-03 and 2026-12-05 review reports, p3). Plan kg-3-distil.toml.
- Queue: #340, #341. After #337 merges: media self-test on 9150, #296.

## 2026-12-05 20:00 tick
- 17:30-20:00: all three workers (#324, #327, #337) stopped on the Claude usage limit (reset 20:00). Status bar shows the 7-day usage at 84%.
- State: #324 PR #343 shellcheck fix committed, not pushed; core and mcp mutation failing. #327 PR #342 web e2e and pipeline mutation failing. #337 uncommitted work (build-whisper.sh, check-whisper-isa.sh).
- Workers show "continue automatically at 8pm". Next tick: if no new commits, send a resume prompt in the pane (relaunch is a no-op while active, #246).
- 20:02: resume prompts sent to wG:p57 (#337), wG:p59 (#324), w5:p40 (#327); all three working. herdr send-keys rejects C-u: send-text + Enter works.

## 2026-12-05 20:20 tick
- Merged PR #342 (#327, SEC-12-05, D82 child users). The worker could not run test-install.sh or shellcheck; dispatched deploy-tests.yml on main (run 47558562848). Check its result next tick.
- Finding: the child users, doas and claude.env exist only on fresh installs; the update path (squirrel.sh) does not create them. Updated guests keep old behaviour (safe, not hardened). Planned #344 (p2) to migrate existing guests in the update, with a rollback rule.
- Claimed #340 (kg-3), dispatch running in the background. Queue: #341, #344.
- 20:25: deploy-tests run 47558562848 failed on DNS transient errors in the container (apk), not on #342; reran failed jobs. PR #343 conflicts with main after #342; told the #324 worker to rebase.
- 20:30: owner request: new items pop into the open list over /api/live. Planned #345 (p1, next in queue ahead of #341, #344). /api/live today only sends progress/settled for processing items.
- 20:35: owner decision for #345: non-matching new item -> toast 'New item not matching filters'. Commented on #345.

## 2026-12-05 20:40 tick
- deploy-tests run 47558562848 failed twice on apk DNS errors inside the test container (first ever run of the workflow). release.yml needs deploy-tests, so the next release is blocked. Planned #347 (p1). Queue: #347, #345, #341, #344.
- #340 kg-3 has PR #346 (CI pending). PR #343 still conflicts; its worker is working. #337 worker waits on its own monitors for an emulated x64 build.
- 20:55: owner: reel Dgkmm3yIXNy repo not found. Cause: caption has no repo; page keywords meta has openai,mcpfs; openai/mcpfs exists. Planned #348 (p1). Queue: #347, #345, #348, #341, #344.
- 21:05: owner: "YouTube media" is more than YouTube; podcast chain pca.st -> pocketcasts (403 to curl UA, 200 to browser UA; page holds the libsyn mp3) -> libsyn page -> feed (no podcast:transcript, 46:17, 67 MB). Planned #349 media rename (p1, old YouTube:* keys read for one release), #350 podcast extractor (p1, blocked by #349, the owner's chain as fixture), #351 reel audio (p2, blocked by #349). #296 should use the Media names (comment posted).
- Queue: #347, #345, #348, #349, #350, #341, #344, #351. #296 after #337 + self-test.
- 21:15: owner suggests Azure AI Foundry transcription like tatl (Azure AI Speech fast transcription, AzureFastTranscriptionClient.cs). Planned #352 (p1, after #349): second ITranscriber chosen by Media:Transcriber; owner must supply endpoint+key in the install env. Queue: #347, #345, #348, #349, #352, #350, #341, #344, #351.

## 2026-12-05 21:25 tick
- Merged PR #346 (#340 kg-3 distil step, lane knowledge). Real run proof: existing topic matched, 2 calls, 5180/7405 chars. Gap: "for FreeRange" became only a project entity, no topic. Planned #353 (p1): note-named project -> proposed project topic, with a deterministic backstop.
- Claimed #347 (deploy-tests DNS); dispatch running in the background.
- Queue: #345, #348, #353, #349, #352, #350, #341, #344, #351.

## 2026-12-05 21:40 tick
- Merged PR #354 (#337 whisper Ivy Bridge: GGML_BMI2=OFF, MA_NO_FLAC, check-whisper-isa.sh, qemu IvyBridge run). Testing the worker's final x64 build (scratchpad newy/whisper-cli, 20:10) on canary 9150: old binary kept as whisper-cli.v0121.
- 21:55: owner: create an item on the web page too. Planned #355 (p1, after #345): Add button + dialog, offline-first share path. Queue: #348, #353, #355, #349, #352, #350, #341, #344, #351.
- 22:05: self-test with #354 build on canary 9150: 536 s for 600 s audio = 3216 s/audio hour (~0.9x real time), peak RAM 889 MiB, CPU 183%. Posted on #296 (RAM tight on 1536 MB). Canary 9150 destroyed.
- 22:30: owner: GitHub Pages site out of date (site/ last changed 2026-12-02). Planned #357 (p2): refresh content and screenshots, plus a check that the page version matches the newest CHANGELOG release.
- 22:40: PR #356 (#345) held: the toast decision (comment on #345) is not implemented. Relaunch reason sent and typed into pane wG:p5F. Do not merge #356 until the toast and its proof are in.
- 22:42: relaunch of #345 worked (old pane had exited; new pane wG:p5J, slot-2) with the toast reason.
- 22:10: merged PR #356 (#345 live pop-in + toast; toast is an inline short-status line in the house style). Claimed #348, dispatch in background. PR #343 pipeline mutation job running 45 min (normal 9 min), should time out.
- 22:25: merged PR #358 (#348 Instagram keywords -> repo; fixture gives openai/mcpfs, comment ignored; 6 pairs + 1 search cap). After the next release: rerun links on potato item ace7eab1-506c-4472-b52f-cdab0f7634ba. Claimed #353, dispatch in background.
- 22:35: #347 PR #360: cause = test setup copied the runner's ExtServers (127.0.0.53 host loopback stub) into the container; product firewall allows DNS. Green deploy-tests run 47569844873. #353 PR #359. Cron recreated (next release steps included).

## 2026-12-05 22:45 tick
- Merged PR #359 (#353 note project -> topic; fake-CLI proof only, check on potato after release) and PR #360 (#347 deploy-tests DNS). Releases unblocked.
- Planned #361 (v0.13.0 release notes). Claimed #361 and #355; dispatch in background.
- After #361 merges: tag v0.13.0 (two commands), wait for release.yml (now runs deploy-tests), canary 9150 from v0.12.1, update potato, run squirrel-install.sh once on potato for SEC-12-05 (owner action line) or wait for #344, rerun links on item ace7eab1 (expect openai/mcpfs), check a FreeRange note item.
- 22:50 OWNER RULE: 'stop asking for me to do the release, you do it'. CoS does the whole release end to end, including every 'owner action' step on potato (e.g. squirrel-install.sh for SEC-12-05). Do not list owner actions for releases.

## 2026-12-05 23:00 release v0.13.0
- Shepherd merged PR #343 (#324 build cleanup, internal; not in the 0.13.0 notes) and PR #362 (#361 notes). Tagged and pushed v0.13.0 (e1a03dd). release.yml run 47572078483 running (includes deploy-tests).
- Dispatched #349 (Media rename) and #344 (child users on update).
- Next: when the release publishes: canary 9150 from v0.12.1 -> v0.13.0, destroy, update potato, squirrel-install.sh on potato, links rerun on ace7eab1.
- 23:15: PR #365 (#355 add link) proof OK (12 shots). PR #364 (#344) holding until its branch deploy-tests run 47572585578 passes (shepherd would merge #364 first). Release run 47572078483 still building.

## 2026-12-05 23:30 v0.13.0 release FAILED (not published)
- release.yml 47572078483: tarballs built; deploy-tests test-install.sh failed (fresh install: "not healthy" right after "running and healthy"); the release job was skipped, so no GitHub release v0.13.0 exists. Tag v0.13.0 exists (e1a03dd).
- #364 branch deploy-tests 47572585578: test-update-from-v0.1.0.sh failed too -> main regression. Suspect 6b602d7 (#324, PR #343) moved wait_healthy into squirrel.sh ('bash $ops wait-healthy').
- Asked the #344 worker (pane wG:p5S, slot-2) to fix the root cause in PR #364 with a test and a green deploy-tests run. Hold #364/#365 until then.
- Plan after the fix: release as v0.13.1 (new CHANGELOG section that says 0.13.0 was not published; do not move the v0.13.0 tag). Canary 9150 (v0.12.1) stays up for that.
- 23:40: merged PR #363 (#349 Media rename, D84). The next shepherd run merged PR #364 (#344) although the dry-run said none (CI finished in between) -> filed a factory suggestion (shepherd --only/--expect). #364 includes 'env_value must not fail on a missing file under set -e'. Its branch deploy-tests run 47573910971 still running; started deploy-tests on main: run 47574168749. Release v0.13.1 only after main deploy-tests are green.
- Dispatched #352 (Azure Speech) and #350 (podcast extractor, unblocked by #349). #355 PR #365 still to merge.
- 23:50: merged PR #365 (#355 add link). Claimed #341 (review reports), dispatch in background. Waiting on deploy-tests main run 47574168749 before v0.13.1 notes.

## 2026-12-05 23:55 WIND-DOWN (owner: "let what's running finish, but don't start anything new. I'll tell you when")
- Running: #352 Azure Speech (PR #367, mutation fix), #350 podcast extractor (PR #368, CI), #341 review reports (verify failed, worker running). Ticks only merge finished PRs and send fixes. No new dispatch, no release, no potato changes.
- RESUME CHECKLIST when the owner says go:
  1. deploy-tests on main run 47574168749 (update test passed; install test was running). If green: release-notes task for v0.13.1 (0.13.0 tag exists but was never published; content = 0.13.0 notes + #344 child users on update + #349 Media rename + #355 add link + #352/#350 if merged), tag v0.13.1, canary 9150 (still running v0.12.1, tag squirrel) -> v0.13.1, destroy 9150, update potato, rerun links on item ace7eab1-506c-4472-b52f-cdab0f7634ba (expect openai/mcpfs), check a FreeRange-note item gets a project topic.
  2. If main install test is red: dispatch a fix (suspect 6b602d7 wait-healthy move).
  3. Queue: #296 Media enable on potato (Media__* names; 3216 s/audio hour, 889 MiB of 1536 MB), #351 reel audio, #357 site refresh, #23 step 4b after the release with #338 is on potato.
  4. Factory suggestion filed: shepherd --only/--expect (race merged #364 and #343 unexpectedly).

- 22:27Z tick: merged PR #367 (#352 Azure AI Speech transcriber; not UI; opt-in by config). Still running: #350 (PR #368, mutation fix pending CI), #341 (PR #369, pipeline mutation pending).
- 22:36Z tick: merged PR #368 (#350 podcast extractor; not UI; real episode run still to do after release). PR #369 (#341) pipeline mutation job in progress since 22:08Z (45 min timeout; PR touches YtDlpRunnerTests.cs, possible hang).
- 22:41Z tick: PR #369 mutation hang diagnosed: YtDlpRunnerTests endless grandchild loop survives a no-kill mutant. Prompted the slot-3 worker (wG:p61) to bound the loop.
- 22:46Z tick: PR #369 worker pushed 2199496 (bounded loop) and its pane closed. Shepherd dry-run said would_merge, but the mutation run for 2199496 was still queued and had no check yet: HELD (no real shepherd run). Cancelled the hung superseded run 47575188218. Filed suggestion #370. Next: merge #369 only after its mutation check reports green.
- 07:54Z tick (2026-12-06): PR #369 mutation run 47578361433 hit the 45 min timeout again (pipeline job cancelled 23:32Z, gate failed), so the bounded loop did not cure it. Cancelled job logs are gone (BlobNotFound). Worker pane closed. Running Stryker pipeline --since locally in slot-3 (output in scratchpad stryker-369) to find the hang. No merge.

## WIND-DOWN COMPLETE (2026-12-06 ~08:00Z)

- No squirrel worker pane runs. Cron job a6317ba7 deleted.
- Merged during wind-down: PR #367 (#352 Azure AI Speech transcriber), PR #368 (#350 podcast extractor).
- Open: #341 / PR #369 (docs reviews + 10-line YtDlpRunnerTests kill-test change). Session phase ready_for_review, worker gone.
  - CI pipeline mutation job hit the 45 min timeout twice (runs 47575188218 on e1bf8e1, 47578361433 on 2199496). Cancelled-job logs are gone.
  - Local repro failed to reproduce: Stryker `--since:origin/main` fails in a worktree ("No branch or tag or commit found"); `--since:<merge-base sha>` tests 0 mutants (score not calculated) in 42 s. So CI mutates YtDlpRunner mutants against the changed test and something hangs; locally nothing runs.
  - Options on resume: (a) relaunch #341 with a reason: drop the YtDlpRunnerTests change from this docs PR and file it separately; (b) rerun the mutation workflow once with job logs streamed (`gh run watch`) to see the stuck mutant before the timeout; (c) add a per-test timeout ([Fact(Timeout=...)]) to the kill test.
  - Do NOT run a real shepherd while the mutation run for the PR head is queued: suggestion #370 (shepherd merges when a workflow run has no check runs yet).
- Resume checklist above (deploy-tests run 47574168749, v0.13.1 release, canary 9150, potato update, reel links rerun, FreeRange topic check, queue #296 #351 #357 #23-4b) still applies. Add: real podcast episode run after release (#350), Azure Speech config stays off until an endpoint exists (#352).
- 10:29Z: owner "try merging again". Reran PR #369 failed mutation jobs (run 47578361433): pipeline job cancelled at timeout again (09:32Z-10:27Z), third time. Relaunched #341 worker: revert YtDlpRunnerTests.cs to main so the PR is docs only. The flaky kill test (A_timeout_kills_the_process_tree) still needs its own issue on resume.
- 10:35Z: PR #369 (#341) merged, docs only (worker reverted YtDlpRunnerTests.cs at 235306e; ci and mutation green). Cron bdd4bd28 deleted. No session active. Follow-up on resume: file an issue for the flaky kill test A_timeout_kills_the_process_tree, and note a test-file change can make the pipeline mutation job exceed its 45 min timeout.

# Update 2026-12-12 15:20 (session end)
- Shipped today: v0.14.0 .. v0.16.3. Ubuntu base (D87) live on guest 9100 (v0.16.3, healthy, DB UTF8; old DB kept as squirrel_sqlascii_20261212-144506). Alpine guest 9101 destroyed.
- Merged: #399 #400 #401 #402 #405 #406 #408 #409 #410 #411 #413 #414 #416 #418 #419 #424 #425 #427 #428 #430 #432 #434 #436.
- 7 reels + 1 podcast on 9100: all reels have transcripts and summaries; 7 topics, 71 entities. Owner still to press Build digest.
- PR #403 closed by owner decision; #386 claimable again; reuse branch factory/386-feat-pipeline-browser-fallback-agent-bro (see #386 comment).
- Mutation workflow disabled (owner). Re-enable: gh workflow enable mutation.
- No session active, no cron. Full state and open questions: HANDOFF.md (iteration 4).

# Update 2026-12-15 (session resume)
- factory 0.3.10 rejected the old config: the clone was on stale branch chore/factory-config-update. Switched to main (ff to 9fba503). Owner's .gitignore/apm.lock.yaml changes kept. 5 untracked docs/reviews files moved to .factory/local/untracked-backup-2026-12-15/.
- CLI changes: claim+dispatch -> `factory start <N>`; `factory file` replaces `suggest`.
- tatl: same CONFIG_INVALID, cause = local checkout on web/upload-and-task-flow (PR #384) with old factory.toml; tatl origin/main is fine. Not changed; owner told.
- #386 started: slot-1, pane w5:p67, branch from main. Old commits kept in local branch backup/386-browser-fallback (ac12f80). Remote rename/delete was blocked by auto mode.
- #296 not started: needs 3 YouTube captures on 9100 with the owner's browser cookie.
- 10:01Z: #386 merged (PR #440, 7f40a3d; Browser:Enabled default false; installer does not yet install agent-browser or the browser child user; real-browser run not done). First shepherd run said merge_skipped without reason, second merged -> suggestion xebia/xms-factory#1877. 0.3.10: shepherd has no --dispatch-fixes (fix is default); use --no-auto-update.
- #387 (Instagram author comments) started: slot-1, pane w5:p68.
- 10:15Z: PR #441 (#387) HELD: PR body lacks the yt-dlp reachability result (issue item 4) and the agreement statement (item 6). Fix request sent to pane w5:p68. Do not run the real shepherd until the body has both.
- 10:30Z: #387 merged (PR #441). Live yt-dlp 2026.12.12: reel JSON has 12 of 226 comments, no is_pinned, no author flag; author matched by author_id == uploader_id. Pinned comments and comments beyond yt-dlp's first page need the browser route (#386, Browser off, agent-browser not installed): open question for the owner.
- 10:45Z owner: "2 yes" (browser install + comments via browser); "3 release when something is releasable (currently proxmox offline)".
  Plan .factory/plans/browser-host.toml -> #442 installer agent-browser+Chrome+squirrel-browser user, Browser on (slot-1 w5:p69); #443 comments via browser, spike first (slot-2 w5:p6A).
  Release plan: after #442 merges -> v0.17.0 notes task, tag, release.yml (deploy-tests). Canary + 9100 update wait until pve-dev is online.
  Not taken: Dependabot #437 (bumps Microsoft.Bcl.Cryptography to 11.0.1, a .NET 11 package vs D70) and #371 (actions) left for the owner; #389/#97 old PRs need an owner close decision.
- 11:20Z: #443 spike: logged-out reel page has comment_count but no comment text or pinned marker -> no code; session released, issue closed (not planned). Suggestion filed: 0.3.10 has no factory complete.
- 12:25Z: deploy-tests 49533945977 (#442 branch) hung 30 min in test-install.sh; owner: connection issue, retry. Cancelled and reran (attempt 2); worker told.
- 12:45Z: #442 merged (PR #444, 5d532ee). agent-browser 0.45.1 + Chrome for Testing 159.0.8154.59, user squirrel-browser, Browser on by default. Peak RSS 1649 MiB summed (upper bound; PSS unreadable in CI container) vs 1536 MB guest. One worker loop: fetch and media never run together.
  BEFORE updating 9100: on canary 9150 run squirrel-browser-selftest and measure real PSS (as root: smaps_rollup). If too big: raise guest RAM (host-level? no: pct set memory on 91xx is a guest change) or set Browser__Enabled=false.
- Release v0.17.0: plan .factory/plans/release-0.17.0.toml -> #445 notes, slot-1 pane w5:p6B. After merge: git tag -a v0.17.0, git push origin v0.17.0, watch release.yml.
- Worker note: .claude/skills (factory-worker, chief-of-staff) still name commands 0.3.10 lacks (submit, report --done, complete, dispatch, claim). Owner's uncommitted apm.lock.yaml bumps xms-factory 933f805 -> 299c6c1; apm install not run. Owner to decide.
- 13:00Z: #445 merged (PR #446, abb6f39). Tag v0.17.0 pushed. release.yml running (includes deploy-tests). Next: when published and pve-dev is online: canary 9150 -> v0.17.0, squirrel-browser-selftest + real PSS, then update 9100.
- 13:18Z: v0.17.0 PUBLISHED (release.yml 49544577644 green incl. deploy-tests, 9 assets). pve-dev offline. Cron adb48f6f (every 30 min) does the canary (check 9150 OS first; fresh Ubuntu canary in 9151+ if 9150 is Alpine) + browser PSS + 9100 update when pve-dev is reachable. No factory session active; no product candidate.
