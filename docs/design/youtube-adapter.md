# Design note: YouTube adapter with audio transcription (#11)

> History note (D87): this document is a dated snapshot written when the base OS was Alpine. Alpine, `apk`, OpenRC and musl references below are history. The base OS is now Ubuntu 24.04 LTS (DESIGN.md D87).

Status: proposal, 2026-12-05. No product code. The Chief of Staff can turn section 6 into factory tasks.
Code citations are `file:line` on `main` at commit `9137f23`. Versions and prices come from primary sources (section 7), read on 2026-12-05.
Labels: **[estimate]** = my arithmetic from cited numbers. **Assumption** = not verified; a task must prove it. A number without a label is quoted from the cited source.

Later note: the shared audio path is now called "Media" and its settings are `Media:*` (DESIGN.md D84). This note keeps the original names as history.

## 1. Goal and constraints

The owner saves YouTube talks. Today they get no summary of the spoken content. The worker fetches the watch page and summarises its thin description (DESIGN.md:235, :237).

What the code gives us:

- `sourceType` `youtube` already exists. `SourceTypes.FromUrl` maps `youtube.com`, `youtu.be` and their subdomains (`src/Squirrel.Core/SourceTypes.cs:8,18-19,28-40`). The capture validator sets it at save time (`src/Squirrel.Core/CaptureValidator.cs:58`).
- Each item has a plan: one handler per step, first registered handler that `CanHandle` the item wins (`src/Squirrel.Core/Pipeline/IHandler.cs:123-134`). The steps are `fetch`, `extract`, `summarise`, `links` (`src/Squirrel.Core/Contract.cs:285-294`).
- Handlers declare `Inputs` and `Outputs` (`IHandler.cs:26,29`). The runner saves the outputs of a done step in the content store and reloads the needed inputs on a resume (`src/Squirrel.Core/Pipeline/PipelineRunner.cs:81-92`, `:154-184`).
- The content store holds **text only**: `SaveAsync(itemId, name, string text)` (`src/Squirrel.Core/Ports.cs:49-56`). Audio cannot go in it.
- The worker is one loop. It claims from `Worker:Lanes` in priority order and runs one job at a time (`src/Squirrel.Core/Pipeline/JobProcessor.cs:32,48-55`; `docs/pipeline-contract.md:92`). A lease of 2 minutes is renewed while a job runs (`JobProcessor.cs:9,106`).
- Azure is capture-only (D47, DESIGN.md:136). The adapter is self-hosted only.
- The worker runs as user `squirrel-worker` with no IPv6 egress (D66, `deploy/proxmox/install/squirrel-onlink6.sh:13-16`) and no compilers (D33, DESIGN.md:105). The default LXC has 2 CPU, 4096 MB RAM and an 8 GB disk (`deploy/proxmox/ct/squirrel.sh:23-27`).

## 2. Q1: Where it fits

### 2.1 Plan shape

| Option | For | Against |
|---|---|---|
| A. Two handlers on existing steps. `fetch`: new `YouTubeMetadata` (yt-dlp, no download). `extract`: new `YouTubeTranscript` (captions, else audio + whisper). `summarise` and `links` stay as they are | No contract change to the step list. `fromStep` values stay valid. The registry already picks by `sourceType` (register specific before generic, `src/Squirrel.Worker/WorkerSetup.cs:37-43`). Progress shows 4 steps as before (D61) | `extract` can run for an hour; the step name hides "transcribing" |
| B. New step `transcribe` between `fetch` and `extract` | Clear progress label. Resume from `transcribe` is explicit | Changes `PipelineSteps.InOrder` (`Contract.cs:293`), the `fromStep` check and its error text (`src/Squirrel.Core/CaptureEndpoints.cs:176-181`), the PWA step list, and the contract. Every web item then has a plan entry that must be skipped |

**Recommendation: A.** Put the progress text in the step result (`source`, `durationSeconds`), not in a new step. Revisit B only if the PWA needs a separate "transcribing" label.

### 2.2 Artifacts and resume

| Step | Handler | Inputs | Outputs (content store, text) |
|---|---|---|---|
| fetch | `YouTubeMetadata` | none | `video.json` (id, title, uploader, duration, caption languages, `isLive`), `title` |
| extract | `YouTubeTranscript` | `video.json` | `text` (the transcript) |
| summarise | `ClaudeCodeHeadless` (existing) | `text`, `title` (`ClaudeCodeHeadless.cs:58`) | `summary-title` |

- `video.json` is a new artifact name in `Artifacts` (`Contract.cs:297-304`) and in `docs/pipeline-contract.md` ("Artifacts", line 137). `YouTubeMetadata` writes `title`, so the summarise handler needs no change.
- `fromStep` `summarise` re-runs only the summary from the stored `text`. `fromStep` `extract` re-runs the transcript from `video.json` and downloads the audio again. `fromStep` `fetch` refreshes the metadata. This matches the resume rule (`PipelineRunner.cs:154-184`).
- The audio file is **not** an artifact. It lives in a per-run temp folder (section 5) and is deleted at the end of the step. The transcript text is the cache.
- `ClaudeCodeHeadless` cuts its input at `MaxInputChars` = 60,000 characters (`ClaudeCodeHeadless.cs:23`). A 90-minute talk is about 80,000 to 100,000 characters **[estimate: ~150 words per minute × 6 characters]**. The summary would cover only the start. Task 4 (`yt-4-transcript`) must handle this (summary of long text: first and last parts, or a map-reduce call). This is a real gap, not a detail.

### 2.3 Can captions skip transcription?

Yes. Order inside `YouTubeTranscript`: manual captions, then YouTube auto-captions, then audio transcription. `docs/research/instagram-enrichment.md` (section 1, "YouTube") already states that YouTube auto-captions are public and that yt-dlp reads them logged out. yt-dlp has `--write-auto-subs` and `--write-subs` (README lines 894 and the nearby option).

| Option | For | Against |
|---|---|---|
| A. Captions first, whisper as fallback | Most videos cost no CPU and no download of video or audio. Seconds, not minutes | Auto-captions have errors and no punctuation. A rolling VTT repeats lines (**Assumption**, de-duplication needed) |
| B. Always whisper | One quality level, one code path | An hour of CPU for every talk, also when good captions exist |
| C. Captions only, no audio path | Smallest build | Videos without captions stay unsummarised |

**Recommendation: A.** Config `YouTube:Captions` = `manual-then-auto` (default), `manual`, or `off`. The step result records `source`: `captions-manual`, `captions-auto` or `whisper`, and the handler `Configuration` includes it so the config hash changes with the setting (`StepConfig.Hash`, `IHandler.cs:137-138`). A manual `reprocess` with `YouTube:Captions=off` forces whisper.

## 3. Q2: Transcription engine

### 3.1 What exists in the LXC

Alpine 3.23 (the LXC base, `deploy/proxmox/ct/squirrel.sh:29`), checked in `APKINDEX` of `dl-cdn.alpinelinux.org/alpine/v3.23/{main,community}/x86_64` on 2026-12-05:

| Package | Repo | Version | Note |
|---|---|---|---|
| `yt-dlp` | community | 2026.03.17-r0 | upstream latest is 2026.11.23 (8 months newer). See section 4 |
| `ffmpeg` | community | 8.0.1-r1 | 628 KB package + libs |
| `python3` | main | 3.12.16-r0 | a dependency of the apk `yt-dlp` |
| `deno` | community | 2.3.1-r5 | 92.8 MB installed; yt-dlp needs deno ≥ 2.3.0 |
| `quickjs` | community | 0.20250426-r0 | 1.9 MB installed |
| `yt-dlp-ejs` | community | 0.8.0-r0 | 165 KB |
| `whisper.cpp` | none | — | not in v3.23 `main` or `community`, and no `whisper*` package in `edge/testing` |

So whisper.cpp must be built outside the LXC (D33: no compilers on the guest). `faster-whisper` 1.2.1 (PyPI) needs Python plus CTranslate2 wheels. Whether musl wheels exist is **Assumption: not verified**. It also adds a Python stack to a host that has none. I do not recommend it.

### 3.2 Local engines, small model, CPU

whisper.cpp memory table (README "Memory usage"): tiny 75 MiB disk / ~273 MB RAM; base 142 MiB / ~388 MB; small 466 MiB / ~852 MB; medium 1.5 GiB / ~2.1 GB; large 2.9 GiB / ~3.9 GB.

faster-whisper README benchmark, small model, 13 minutes of audio, 8 threads, Intel i7-12700K, beam size 5:

| Engine | Time | RAM |
|---|---|---|
| whisper.cpp, fp32 | 2m05s | 1049 MB |
| faster-whisper, fp32 | 2m37s | 2257 MB |
| faster-whisper, int8 | 1m42s | 1477 MB |

**[estimate]** whisper.cpp small on that desktop CPU: 13 min / 125 s ≈ 6.2× real time, so ≈ 10 minutes per audio hour. The default LXC has 2 vCPU. If its CPU is 3 to 4 times slower per job (**Assumption**: depends on the Proxmox host), expect 30 to 40 minutes per audio hour with `small`, and about 1 GB RAM. `medium` is about 3 times slower and needs 2.1 GB: not for 2 vCPU. Task 2 (`yt-2-spike-install`) must measure speed on the real host and set the duration limit from the number.

### 3.3 Services (prices per primary source)

| Service | Model | Price | Hour | Notes |
|---|---|---|---|---|
| OpenAI | `gpt-transcribe` | $0.0045 / min | $0.27 | recommended by OpenAI for new work |
| OpenAI | `gpt-4o-mini-transcribe` | $0.003 / min | $0.18 | deprecated, shuts down 2027-02-26 |
| OpenAI | `gpt-4o-transcribe`, `whisper-1` | $0.006 / min | $0.36 | both deprecated, shut down 2027-02-26 |
| Deepgram | Nova-3 monolingual, pre-recorded | $0.0043 / min | $0.258 | $200 free credit, does not expire (FAQ) |
| Azure AI Speech | batch / fast transcription | not found | — | the pricing page rendered blank price cells ("$- per hour"). **Unverified** |

Hour column = per-minute price × 60 (my arithmetic). OpenAI limit: files up to 25 MB, so a long talk needs chunking. For comparison, the Instagram note quotes hosted speech-to-text at about $0.0007 to $0.006 per minute (`docs/research/instagram-enrichment.md`, section 1); the current OpenAI and Deepgram figures sit inside that range.

Data leaving the house: the audio of a public video leaves, plus the fact that the owner saved it, tied to the API key. The owner's own data (notes, tags) does not leave. The summary step already sends the transcript to Claude (D20, D46), so the transcript text leaves in either case; a hosted engine adds the audio and one more processor.

| Option | For | Against |
|---|---|---|
| A. Local whisper.cpp `small` | No per-use cost, no new processor, works offline from the speech engine's side. Same trust model as D46 for text | Slow on 2 vCPU. CI must build a musl binary. The model file (466 MiB) must be fetched and pinned |
| B. OpenAI `gpt-transcribe` | Fast. About $0.27 per hour. No CPU use | Audio leaves. Model names change and deprecations are scheduled (three models end 2027-02-26). 25 MB limit |
| C. Deepgram Nova-3 | $0.258 per hour. Free credit covers hundreds of hours | One more vendor and key |

**Recommendation: A, behind a small port.** `ITranscriber` (audio file path in, text out, language optional) with one adapter, `WhisperCppTranscriber`, which runs the pinned binary. A hosted adapter can follow later with no change to the handler. Reason: the owner saves a few talks, the cost is time and not money, and the project keeps the data local where it can (D20). If the measured speed on the real LXC is worse than 1× real time for `small`, use `base` or move to B for that host. The language setting is `auto` (whisper detects it; the owner mixes Dutch and English **Assumption**).

## 4. Q3: yt-dlp in the LXC

### 4.1 Install and update

yt-dlp breaks when YouTube changes. Upstream ships frequently (latest 2026.11.23; the stock Alpine package is 2026.03.17). yt-dlp itself warns when a version is older than 90 days (README, "Update" section).

| Option | For | Against |
|---|---|---|
| A. `apk add yt-dlp` (community) | Fits D32 and D33: signed, patched by the nightly `apk upgrade` (`deploy/proxmox/install/squirrel.sh:362-368`) | Lags upstream by months. Pulls `python3`. Alpine updates only per stable-branch policy, so YouTube breakage can last weeks |
| B. Pinned standalone binary `yt-dlp_musllinux` (41 MB) from the GitHub release, installed by `squirrel-update` | Current. No Python on the host. Release ships `SHA2-256SUMS` and a GPG signature `SHA2-256SUMS.sig` (README "Release Files") | A new update path outside `apk`. We must verify checksum and signature ourselves (like D55 for our own releases) |
| C. `yt-dlp -U` self-update at runtime | Zero ops | The service user would need write access to the binary and network access to GitHub. Breaks the read-only app rule (D33). No review of what runs |

**Recommendation: B, pinned and verified, updated by a new `squirrel-ytdlp-update` script** that the nightly cron (D33) runs. It downloads `SHA2-256SUMS` and `.sig`, checks the GPG signature against the key committed in the repo, checks the SHA-256, runs `yt-dlp --version` as a smoke test, and swaps the binary atomically (keep the previous one for rollback, like D34). Binary folder is root-owned and read-only for `squirrel-worker`. The worker records `yt-dlp --version` in the step result, so the history shows which version produced a transcript. The release binary needs a JavaScript runtime for full YouTube support (README "Dependencies", `yt-dlp-ejs`; wiki: deno minimum 2.3.0, Node minimum 22.0.0, QuickJS also supported, enabled with `--js-runtimes quickjs`). Use `apk add quickjs ffmpeg`: 1.9 MB against 92.8 MB for deno. Whether the musllinux binary finds `yt-dlp-ejs` components and works with QuickJS on Alpine is **Assumption**; task 2 proves it, with deno as the fallback.

A failed update must not break items: if the smoke test fails, keep the old binary and log it. A YouTube extraction error (not a network error) ends the step as `needs-extractor` with error `youtube-extractor-failed: <first line>` so the owner sees that an update is needed, and a `reprocess` after the update fixes it (`docs/pipeline-contract.md:130`).

### 4.2 Network rules and the public-address fence

The fence today: `SafeConnect` resolves the host once, drops IPv6, keeps only public IPv4, and connects to the checked address (`src/Squirrel.Pipeline/PublicAddress.cs:43-75`; D66, DESIGN.md:178). It is the `ConnectCallback` of the `HttpClient` in `GenericHttpFetch` (`WorkerSetup.cs:37-38`). **yt-dlp is a child process with its own sockets, so none of this applies to it.** Also, yt-dlp follows redirects and reads manifest URLs from YouTube answers, so a hostile or changed answer could point at an internal address.

What already holds: the IPv6 reject rule matches `meta skuid "squirrel-worker"`, so it also covers child processes (`squirrel-onlink6.sh:13-16`). yt-dlp has `-4` to force IPv4 (README line 465).

| Option | For | Against |
|---|---|---|
| A. Trust yt-dlp, restrict only by the video id and the extractor | Smallest | No fence on redirects or manifest hosts. SSRF to the LAN is possible if YouTube or a CDN answer is bad |
| B. In-process loopback CONNECT proxy using `SafeConnect`; run yt-dlp with `--proxy http://127.0.0.1:<port>` | The same check code and the same rules as D66. One place to log blocked hosts. Works for every yt-dlp HTTP request | New component (small: accept CONNECT, resolve with `SafeConnect`, pipe bytes). ffmpeg or other children must also use the proxy (**Assumption**: needs a test) |
| C. A separate OS user plus an nftables rule that allows only public IPv4 | OS-level, covers every child | nftables cannot match "public" the way `PublicAddress` does without a long blocklist; the user switch needs a helper such as `su-exec` or `doas` (**Assumption**: package and policy not checked) |

**Recommendation: B, plus the existing IPv6 rule, plus these yt-dlp flags:** `--ignore-config --no-config-locations`, `--use-extractors youtube` (README line 328), `-4`, `--no-playlist`, `--socket-timeout`, `--sleep-requests`, and **no cookies**. The handler builds the URL itself as `https://www.youtube.com/watch?v=<id>` from an id that matches `^[A-Za-z0-9_-]{11}$`, never passes the saved URL, and never passes `--enable-file-urls`. The proxy denies any host that is not public IPv4 and logs `blocked-address: <host>` with the same text as `BlockedAddressException` (`PublicAddress.cs:6-12`). Add a test that proves a yt-dlp request to `127.0.0.1` and to `169.254.169.254` is refused (task 3). Option C can be added later as defence in depth.

Config: the existing `Fetch:AllowPrivateAddresses` (Development only, `WorkerSetup.cs:23-26`) turns the proxy check off for tests, the same as for `GenericHttpFetch`.

### 4.3 YouTube terms of service risk

YouTube Terms of Service (dated January 5, 2022, `https://www.youtube.com/t/terms`, "Permissions and Restrictions"): you may not "access the Service using any automated means (such as robots, botnets or scrapers)" and may not "access, reproduce, download, distribute ... any part of the Service" except as the service allows, with narrow exceptions (public search engines under robots.txt, written permission, applicable law).

**[reading, not legal advice]** A worker that downloads audio with yt-dlp conflicts with both clauses, the same shape as the Instagram finding (`docs/research/instagram-enrichment.md`, section 2.1: Instagram section 4.2 forbids automated collection). Differences from Instagram:

- YouTube has no per-account ban risk here, because we use **no login and no cookies** (as D41 sets for Instagram). The risk is a block of the home IP address: YouTube may answer with a bot check **[unverified: no primary source read; anecdotal in yt-dlp issues]**.
- The captions path reads data that YouTube serves to any anonymous viewer; the audio path stores a copy for a short time only (section 5).
- Volume is tiny: one owner, links the owner saved by hand, one at a time.

**Recommendation: accept the residual risk for personal use, and reduce it:** no cookies, no login, one request stream, `--sleep-requests`, honest limits (section 5), captions first (fewer downloads), the audio deleted at the end of the step, nothing re-published (the transcript stays in the owner's own store behind the allow-list). Add one line to DESIGN.md "Risks" and a parked-note: if YouTube blocks the IP, the item ends as `needs-extractor` and the owner can paste a transcript in the note field. Do not add cookie support.

## 5. Q4: Limits

| Limit | Value (config key) | Reason |
|---|---|---|
| Max duration | 90 minutes (`YouTube:MaxDurationMinutes`) | At **[estimate]** 30 to 40 minutes of CPU per audio hour on 2 vCPU, a 90-minute talk takes up to about an hour. Set from the measured speed in task 2. Over the limit: captions still work; no audio is downloaded; step ends `needs-extractor` with `youtube-too-long: <minutes> min, limit <n>` |
| No live or upcoming streams | reject when `is_live` (yt-dlp `--match-filters "!is_live"`, README line 507) | No end to the file |
| Audio download size | 200 MB (`--max-filesize 200M`, README line 494) | Opus or m4a audio of 90 minutes is well below this |
| Converted audio | 16 kHz mono 16-bit WAV = 32 kB/s = 115 MB per hour **[estimate: 16,000 × 2 B]**; 90 min ≈ 173 MB | the input of whisper.cpp |
| Temp disk per job | at most about 400 MB (download + WAV) **[estimate]** | The default disk is 8 GB (`ct/squirrel.sh:26`); one job at a time |
| Temp location | `/var/lib/squirrel-worker/tmp/<runId>/` (mode 0700, owned by `squirrel-worker`; the init script already creates the parent, `squirrel-worker.initd` `start_pre`) | Not `/tmp` shared with other users |
| Cleanup | `finally` deletes the run folder; at worker start, delete folders older than 1 hour | A killed worker leaves no growing disk |
| Timeouts | yt-dlp metadata 60 s; download 15 min; transcription = 2 × audio duration (config); each with its own `CancelAfter`, a kill of the process tree, and a `TimeoutException` so the worker retries (pattern: `ProcessClaudeCli.cs:64,88`; `GenericHttpFetch.cs:137-143`) | A hung child must not hold the loop |
| Retry | the existing job rules (`JobProcessor.cs:12`, max 5 attempts, back-off) | A transcription that fails 5 times is poisoned like any job; to avoid 5 hours of retries, a transcription timeout is a **final** `failed` outcome, not a throw |
| Environment of children | like `ProcessClaudeCli.cs:54-59`: clear and pass only what is needed (no `ConnectionStrings`, no Claude token) | INST-2 |

### 5.1 Queue lane so a long job does not block web items

Today the web host enqueues with lane `null` at two sites (`src/Squirrel.Core/CaptureService.cs:36` and `:118`), and the worker default is `Worker:Lanes=default` (`JobProcessor.cs:32`). A lane takes effect only if (a) the enqueue picks it and (b) the worker polls it. Lanes decide **order**, not parallelism: one loop, one job at a time, no preemption (D50, DESIGN.md:139; `pipeline-contract.md:92`).

| Option | For | Against |
|---|---|---|
| A. Lane `media` for `youtube` items, worker `Worker:Lanes=default,media` | Web items always go first when both wait. Small change: `lane = SourceTypes.YouTube ? "media" : null` at both enqueue sites and the sweep. Works on both queue adapters (`StorageProcessingQueue.cs:120` names the queue per lane) | A web item that arrives **during** a one-hour transcription waits until it ends |
| B. Lane `media` plus a second worker process `squirrel-worker-media` with `Worker:Lanes=media`, and the first worker with `default` only | A web item never waits for media | D50 says no parallel workers yet; a second OpenRC service, heartbeat name (D37) and nice/CPU share to design; the 2 vCPU are shared anyway |
| C. No lane, a duration limit only | Zero change | A 1-hour job blocks everything and also reorders web items behind it |

**Recommendation: A now, with the duration limit from section 5, and `nice -n 10` for whisper.cpp so the web host and Postgres stay responsive on the 2 vCPU.** Measure the worst-case wait in the proof (task 5, `yt-5-lane`). If the owner reports blocked web items, B is a separate task with its own design note. The lane name `media` follows `QueueLanes.IsValid` (`Contract.cs:236-241`). The contract must say which item gets which lane (change `docs/pipeline-contract.md` first).

## 6. Build plan (paste-ready)

Dependency order. Each task has tests and proof. The contract and DESIGN.md come first (CLAUDE.md: "Change the contract first, then the code"). Adjust the plan-file syntax to your `factory plan` schema.

```yaml
- id: yt-1-contract
  title: "docs: contract and DESIGN.md for the YouTube adapter (#11)"
  body: |
    What: change docs only. Add to docs/pipeline-contract.md: artifact `video.json`; handlers YouTubeMetadata (fetch) and
    YouTubeTranscript (extract) with the caption-first order and step-result fields (source, durationSeconds, ytDlpVersion);
    status rules (needs-extractor codes youtube-too-long, youtube-extractor-failed, blocked-address); lane `media` for sourceType youtube.
    Add DESIGN.md decisions (next free D number): plan option A, captions first, whisper.cpp behind ITranscriber, pinned yt-dlp binary,
    loopback proxy fence, limits table, lane `media`; and a risks line for the YouTube terms (docs/design/youtube-adapter.md section 4.3).
    Tests: `factory verify` (docs links and cited paths exist). Proof: link the rendered diff.
  blocked_by: []
- id: yt-2-spike-install
  title: "feat(deploy): yt-dlp, ffmpeg, quickjs and whisper.cpp in the LXC + measured speed"
  body: |
    What: (1) squirrel-ytdlp-update script: download yt-dlp_musllinux, verify SHA2-256SUMS.sig (GPG key committed in repo) and SHA-256,
    smoke test, atomic swap, keep previous; root-owned read-only; call it from the nightly cron and the installer. (2) installer adds
    `apk add ffmpeg quickjs`. (3) CI builds whisper.cpp for linux-musl-x64 on Alpine, ships it and the pinned ggml small model checksum in the
    release tarball (D55 provenance). (4) A script `squirrel-media-selftest` that runs yt-dlp --js-runtimes quickjs on one fixed public
    video with a caption and one without, and times whisper small on a 10-minute file; prints version, seconds per audio hour, peak RAM.
    Tests: shellcheck, installer test in CI on alpine:3.23. Proof: pasted self-test output from the real LXC; if quickjs fails, switch to deno and say so.
  blocked_by: [yt-1-contract]
- id: yt-3-fence-and-runner
  title: "feat(pipeline): YouTubeMetadata handler, yt-dlp runner and the public-address proxy"
  body: |
    What: `YtDlpRunner` (process with cleared environment, flags from design section 4.2, per-call timeout, process-tree kill, temp folder,
    version capture); `PublicAddressProxy` (loopback CONNECT proxy built on SafeConnect); `YouTubeMetadata` (fetch step: id from URL, yt-dlp
    --dump-single-json, writes video.json and title; stops on is_live, unavailable, too long). Register before GenericHttpFetch in WorkerSetup.
    Tests: unit tests with a fake runner; proxy tests that 127.0.0.1, 10.0.0.0/8 and 169.254.169.254 are refused and a public IPv4 stub is allowed;
    id-validation tests. Proof: test output + log lines of one real metadata run.
  blocked_by: [yt-2-spike-install]
- id: yt-4-transcript
  title: "feat(pipeline): YouTubeTranscript handler (captions first, whisper.cpp fallback)"
  body: |
    What: `YouTubeTranscript` (extract step; inputs video.json, output text): manual then auto captions (VTT parser with rolling-cue
    de-duplication), else audio download + ffmpeg to 16 kHz mono WAV + `ITranscriber`/`WhisperCppTranscriber` under `nice`; limits and cleanup from
    design section 5; step result records source. Long text: make the summary of a transcript longer than ClaudeOptions.MaxInputChars
    (ClaudeCodeHeadless.cs:23) cover the whole talk (design 2.2).
    Tests: VTT fixtures (manual, auto with duplicates), fake transcriber, timeout and cleanup tests (temp folder gone after success, failure and cancel),
    over-limit stops as needs-extractor, fromStep summarise reuses text. Proof: the item JSON of a real caption item and a real no-caption item with summaries.
  blocked_by: [yt-3-fence-and-runner]
- id: yt-5-lane
  title: "feat(core,deploy): lane `media` for YouTube items"
  body: |
    What: choose lane `media` for sourceType youtube at both enqueue sites (CaptureService.cs:36, :118) and the sweep; worker.env default
    `Worker:Lanes=default,media`; update the pipeline-contract lane table. Shared adapter suite gets a case for a message with lane `media` (both adapters).
    Tests: CaptureService test for the lane; adapter suite on Postgres and Storage. Proof: log of one web item and one YouTube item queued together,
    web item runs first; measured worst-case wait during a transcription, written in the PR.
  blocked_by: [yt-1-contract]
- id: yt-6-e2e-proof
  title: "test: end-to-end YouTube proof and operator notes"
  body: |
    What: README/deploy notes (limits, config keys, update command, rollback of yt-dlp); one end-to-end run on the real LXC of three videos
    (captions, no captions, over the duration limit) and the PWA screenshot of each card.
    Tests: `factory verify`. Proof: screenshots and the status/step JSON of each item.
  blocked_by: [yt-4-transcript, yt-5-lane]
```

## 7. Sources

All read on 2026-12-05.

- yt-dlp latest release 2026.11.23, assets `yt-dlp_musllinux` (41,238,000 bytes), `SHA2-256SUMS`, `SHA2-256SUMS.sig`: GitHub API `https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest`; README options and "Release Files": `https://github.com/yt-dlp/yt-dlp/blob/master/README.md`; EJS requirement (deno ≥ 2.3.0, Node ≥ 22.0.0, `--js-runtimes quickjs`): `https://github.com/yt-dlp/yt-dlp/wiki/EJS`.
- whisper.cpp latest release v1.9.6 (2026-11-23): `https://api.github.com/repos/ggml-org/whisper.cpp/releases/latest`; memory table: `https://github.com/ggml-org/whisper.cpp`.
- faster-whisper 1.2.1 (PyPI `https://pypi.org/pypi/faster-whisper/json`), MIT license and CPU benchmark: `https://github.com/SYSTRAN/faster-whisper`.
- Alpine v3.23 package versions: `https://dl-cdn.alpinelinux.org/alpine/v3.23/main/x86_64/APKINDEX.tar.gz`, `.../community/x86_64/APKINDEX.tar.gz`, and `https://dl-cdn.alpinelinux.org/alpine/edge/testing/x86_64/APKINDEX.tar.gz` (no whisper package).
- OpenAI prices, deprecation date and the 25 MB limit: `https://developers.openai.com/api/docs/pricing`, `https://developers.openai.com/api/docs/guides/speech-to-text` (the old `platform.openai.com/docs/...` URLs redirect there).
- Deepgram Nova-3 pre-recorded $0.0043/min (monolingual), $200 free credit: `https://deepgram.com/pricing`.
- Azure AI Speech: `https://azure.microsoft.com/en-us/pricing/details/cognitive-services/speech-services/`. The price cells were blank in the fetched page: no Azure price is given here.
- YouTube Terms of Service (English, January 5, 2022): `https://www.youtube.com/t/terms?hl=en&override_hl=1`.

## 8. Open points for the owner

- Which languages do the saved talks use? It decides `small` against `base` and whether a hosted engine is worth it.
- What is the CPU of the Proxmox host? Task 2 measures speed; the duration limit follows from it.
- Is a one-hour wait for a web item during a transcription acceptable (lane option A), or is a second worker (option B) needed?
