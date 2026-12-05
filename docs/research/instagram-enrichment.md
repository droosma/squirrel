# Instagram reel enrichment: research

Date: 2026-12-01. Scope: research only. No code or contract changes. No logins and no credentials were used.
Labels: **[unverified]** = not checked against a primary source. **[anecdotal]** = issue thread, blog or vendor page. **[estimate]** = my arithmetic from cited numbers. **[reading]** = my interpretation of a text, not a legal opinion.
Prior context: DESIGN.md "Parked" (Instagram reels: "No official API, and downloaders break Instagram's terms. Fallback: share a screenshot or screen recording."), D41 (no reuse of the owner's Instagram session, honest user agent), D42 (desktop extension reads the page in the owner's own session), D45 (`GenericHttpFetch`, no cookies), D46 (`claude -p` with `--tools ""`). Capture research: `docs/research/capture-ux.md` (oEmbed changes, Q6).

The owner's example: an adapter gets the transcript; a second adapter finds interesting comments; an agent with Instagram credentials sends the "comment/DM a keyword" message to get a link; an adapter reads screenshots to find the GitHub repo.

## 1. Summary

- **Terms baseline.** Instagram's Terms (effective 1 January 2025) forbid "accessing or collecting information in an automated way without our express permission", also "while logged-in". Meta: "Platform APIs are the only allowable means to access data programmatically". Every scraper path below conflicts with this text.
- **Official API reach.** The Instagram Platform APIs serve only professional (business or creator) accounts. Personal-account APIs ended on 4 December 2024. No official API returns comments, captions tracks or transcripts of another account's reel.
- **One official partial path.** Business Discovery (Facebook Login, the owner needs a professional account, a Facebook Page and a Meta app) returns another professional account's media with `comments_count`, `like_count`, `view_count` and, in most cases, `media_url`. `caption` is a public IG Media field, but the Business Discovery page does not show it [unverified]. The video file could then go to local speech-to-text. Comment text is not documented for this path.
- **Transcript.** Instagram makes auto-captions in the app, but no API field exposes them, and yt-dlp does not extract them. The practical path is audio download (yt-dlp, logged out, fragile) plus Whisper. Local Whisper `small` is affordable on CPU. Hosted STT costs about $0.0007–$0.006 per audio minute.
- **Comments.** Official: only on media that the token owner created. Unofficial: instaloader/instagrapi with a logged-in session (terms conflict, account-ban risk). Client-side: the browser extension reads what the owner already sees.
- **Keyword-to-DM.** Creator-side automations use Meta's official Private Replies API (one message per comment, within 7 days). No official API lets a personal account send DMs or comments on others' media. A user-side agent needs an unofficial client or browser automation.
- **GitHub from frames.** ffmpeg + OCR or a vision model reads on-screen text. GitHub search is cheap. Precision risk is real: forks, similar names, OCR errors. Verification needs a link from the repo back to the creator.
- **YouTube** is different: auto-captions are public and yt-dlp reads them logged out. Comments are in the official Data API with an API key. **TikTok** has auto-captions in its web payload (yt-dlp reads them); its Research API is for academics only.
- **instagram-agent-skill** (the repo the owner linked) is a creator-side writing toolkit. It does not download, transcribe, read comments or send DMs. Its research skill drives the user's own logged-in browser at human speed.

## 2. Shared facts

### 2.1 Terms and policy text

- Instagram Terms of Use, section 4.2, effective 1 January 2025: "You can't attempt to create accounts or access or collect information in unauthorized ways. This includes creating accounts or accessing or collecting information in an automated way without our express permission", "regardless of whether such automated access or collection is undertaken while logged-in to an Instagram account". Also: no circumvention of "technological measures". https://help.instagram.com/581066165581870 (JS page; text read from the Open Terms Archive copy: https://github.com/OpenTermsArchive/pga-versions/blob/main/Instagram/Terms%20of%20Service.md)
- Meta Automated Data Collection policy: "Platform APIs are the only allowable means to access data programmatically, unless you have our prior written permission." It names instagram.com among the domains. https://developers.facebook.com/documentation/development/terms-and-policies/automated-data-collection.md
- Meta Platform APIs need a professional account: "To use the APIs, your app users must have an Instagram professional account." https://developers.facebook.com/docs/instagram-platform/overview
- Basic Display API ended 4 December 2024: "there will no longer be a set of Instagram APIs for consumer developer apps." https://developers.facebook.com/blog/post/2024/09/04/update-on-instagram-basic-display-api
- Instagram oEmbed is "**only** meant to be used for embedding". Use of its metadata for "analytics, extraction, and persisting data" is prohibited. Limit: 1,000 requests per hour. https://developers.facebook.com/docs/instagram-platform/oembed (Tokenless since June 2026, see capture-ux.md Q6.)

### 2.2 Legal context (not legal advice)

- Meta v. Bright Data (N.D. Cal., 23 January 2024): the court held that Facebook and Instagram terms at that time bound logged-in users, not logged-off "visitors". Meta later dropped the case. https://techcrunch.com/2024/01/24/court-rules-in-favor-of-a-web-scraper-bright-data-which-meta-had-used-and-then-sued , https://blog.ericgoldman.org/?p=26009
- [reading] The owner has an Instagram account and accepted the terms. A worker that runs logged out may still be the owner's automated collection. The ruling is one district court decision and does not bind other courts.
- [reading] Account-ban risk applies only to paths that use the owner's account or session. Logged-out paths risk IP rate limits and blocks, not the account.
- Privacy: comments carry usernames of third parties. GDPR Article 2(2)(c) excludes processing "by a natural person in the course of a purely personal or household activity". https://eur-lex.europa.eu/eli/reg/2016/679/oj [reading: a single-user, self-hosted archive probably fits; sending data to hosted APIs adds processors].

### 2.3 What the logged-out server fetch gets today

- OpenGraph title and caption only (DESIGN.md D2, D45). Status `needs-extractor`.
- Instagram rate-limits anonymous access harder on "promiscuous IP addresses" (cloud, VPN, proxy). "logged-in accesses do not seem to be affected." https://instaloader.github.io/troubleshooting.html . A home IP is not in that group [reading].

## 3. Item 1: transcript of a reel

### 3.1 Instagram's own captions

- Instagram generates captions in the app with speech recognition. Source: Instagram Help Center (JS page, text seen only in a search snippet) https://help.instagram.com/iphone-app/225479678901832 [partly unverified].
- The official IG Media node has no subtitle, caption-track or transcript field. Fields include `caption` (the post text), `media_url`, `thumbnail_url`, `comments_count`, `media_product_type`. https://developers.facebook.com/docs/instagram-platform/reference/instagram-media
- yt-dlp's Instagram extractor returns only `id`, `formats`, `duration`, `thumbnails` for media. It extracts no subtitles. https://github.com/yt-dlp/yt-dlp/blob/master/yt_dlp/extractor/instagram.py (read 2026-12-01)
- Supadata (a hosted transcript vendor): "Instagram has no captions, so Supadata transcribes the audio with AI." https://supadata.ai/instagram-transcript-api [anecdotal, vendor]
- Whether a private web or mobile payload carries a caption-track URL: [unverified]. No primary source found.

### 3.2 Getting the audio

| Option | Login | What you get | Reliability | Terms / ban risk |
|---|---|---|---|---|
| yt-dlp, logged out | No | Video/audio file, duration, caption text, sometimes comments embedded in the payload | Fragile. Uses Instagram's internal GraphQL (`doc_id`), then the `/p/` page. Needs `curl_cffi` impersonation for the GraphQL path. Errors include "You have exceeded the rate-limit for accessing posts anonymously". Instagram entries in the 2026 changelog: "Rework extractor" and "Detect when cookies are invalidated" (2026.07.04), "Fix logged-in extraction" (2026.08.19). About 16 Instagram issues on the first issue page between July and November 2026 | Conflicts with section 4.2 (automated collection). No account at stake |
| yt-dlp with the owner's cookies | Yes | Same, plus login-gated posts | Cookie expiry; recent issues #17959, #17124 show cookie-path failures | Conflicts with section 4.2, explicitly "while logged-in". Account at stake. Contradicts D41 |
| Business Discovery `media_url` (official) | Owner's professional account + Meta app | Video URL of a professional account's reel, counts; `caption` [unverified] | Official, versioned API. `media_url` is omitted for some licensed-audio videos and when the owner turned off downloads. Find the reel by paging the account's media by username | Allowed use of the Platform API. Needs the owner to switch to a professional account and create a Facebook Page and app [reading: one-time setup; app review need for own use unverified] |
| Owner shares a screen recording | No | Video file with audio (if recorded) | Stable | None |
| Hosted scrapers (Apify, Supadata) | Vendor-side | Transcript, caption, 10 latest comments (Apify) | Vendor maintains it | The vendor scrapes. Squirrel pays a third party that conflicts with Meta's terms [reading] |

Sources: yt-dlp source above; changelog https://github.com/yt-dlp/yt-dlp/blob/master/Changelog.md ; issues https://github.com/yt-dlp/yt-dlp/issues?q=is%3Aissue+instagram (read 2026-12-01), https://github.com/yt-dlp/yt-dlp/issues/17959 , https://github.com/yt-dlp/yt-dlp/issues/17156 (a reel downloaded without cookies on 2026.07.04; a custom `--user-agent` caused 403); Business Discovery https://developers.facebook.com/docs/instagram-platform/instagram-api-with-facebook-login/business-discovery ; Apify https://apify.com/apify/instagram-reel-scraper (from $1.00–$2.60 per 1,000 reels, transcript extra; page is inconsistent).

Note: D45 says "honest user agent". yt-dlp's Instagram path works by impersonating a browser TLS fingerprint. These two conflict [reading].

### 3.3 Speech-to-text

**Local (CPU only):**

- faster-whisper, model `small`, 13 min audio, 8 threads on Intel Core i7-12700K: int8 1m42s and 1477 MB RAM; fp32 2m37s. whisper.cpp fp32: 2m05s, 1049 MB. MIT license. https://github.com/SYSTRAN/faster-whisper
- whisper.cpp model sizes: tiny 75 MiB / ~273 MB RAM, base 142 MiB / ~388 MB, small 466 MiB / ~852 MB, medium 1.5 GiB / ~2.1 GB, large 2.9 GiB / ~3.9 GB. ARM NEON support. Input: 16 kHz mono WAV (`ffmpeg -i in -ar 16000 -ac 1 -c:a pcm_s16le out.wav`). Quantized models. MIT. https://github.com/ggml-org/whisper.cpp
- arm64: on an RK3588 board, whisper.cpp with 8 threads gave real-time factor 0.16 (base) and 0.47 (small). https://turingpi.com/whisper-cpp-piper-tts-arm64-turing-pi-rk3588/ [anecdotal, vendor blog]
- [estimate] A 60 s reel with `small` int8: about 8 s on the 8-thread x64 benchmark, about 30 s on the RK3588. A 2–4 vCPU LXC is slower in proportion to cores. The LXC already needs 4 GB RAM for Claude Code (D32). `small` adds about 0.9–1.5 GB during a run.
- Cost: electricity only. One model file on disk (466 MiB for `small`).

**Hosted:**

| Service | Price | Notes |
|---|---|---|
| OpenAI `gpt-4o-mini-transcribe` | $0.003 / min | https://developers.openai.com/api/docs/pricing |
| OpenAI `gpt-transcribe` | $0.0045 / min | same |
| OpenAI Whisper, `gpt-4o-transcribe` | $0.006 / min | same |
| Groq `whisper-large-v3-turbo` | $0.04 / hour, min 10 s billed | WER 12% (vendor). https://console.groq.com/docs/speech-to-text |
| Groq `whisper-large-v3` | $0.111 / hour | WER 10.3% (vendor) |

- [estimate] 100 reels of 1 min per month: about $0.07 (Groq turbo) to $0.60 (OpenAI $0.006).
- Privacy: hosted STT sends the creator's audio to a third party. Retention terms of each vendor: [unverified].

### 3.4 Caption and on-screen text (OCR)

- The post caption already arrives through OpenGraph (today). Business Discovery `caption`: [unverified].
- On-screen text needs frames: see item 4 for ffmpeg, OCR and vision options. The OpenGraph image (`og:image`) gives one frame with no video download [reading].

## 4. Item 2: comments

### 4.1 Options

| Option | Login | What you get | Reliability | Terms / ban risk |
|---|---|---|---|---|
| Official IG Media `/comments` | Token of the media's creator | Comments on own media only | Stable | Allowed. Does not cover other accounts' reels: reading needs "An access token from a User who created the IG Media object" https://developers.facebook.com/docs/instagram-platform/instagram-graph-api/reference/ig-media/comments |
| Official Business Discovery | Owner's professional account + app | `comments_count` only. A GET on returned media "will fail due to insufficient permissions" | Stable | Allowed. No comment text documented |
| yt-dlp `--write-comments` | Logged out (partial) or cookies | Reel path: only comments embedded in the media payload. Carousel path calls `api/v1/media/{pk}/comments/` | Fragile, see 3.2. Logged-out return of comments [unverified] | Section 4.2 conflict |
| instaloader | Logged out or logged in | Post comments (logged-in for most data) | Rate-limited: "restarting or reinstantiating Instaloader often within short time is prone to cause a 429". Checkpoint challenges when Instagram "suspects authentication activity" | Section 4.2 conflict. Logged-in = account at stake https://instaloader.github.io/troubleshooting.html |
| instagrapi | Logged in (private mobile API) | Comments, DMs, everything | "Private API automation is fragile in production". Advice: one account per stable IP, reuse sessions, random delays, expect `ChallengeRequired` | Section 4.2 conflict. Account at stake. Repo pushes the paid HikerAPI (affiliate). https://github.com/subzeroid/instagrapi , https://subzeroid.github.io/instagrapi/latest/usage-guide/best-practices/ |
| Hosted scraper (Apify) | Vendor-side | Latest 10 comments with replies, likes, timestamps | Vendor maintains it | Vendor scrapes; GDPR note on the vendor page. https://apify.com/apify/instagram-reel-scraper |
| Browser extension, client-side | Owner already logged in, in their own browser | Comments that the page has loaded (top comments; more after scrolling or "view replies") | DOM changes break selectors [unverified, no primary source]. Desktop only for Chromium; Android Chrome has no extensions | [reading] One page that the owner opened and triggered by hand is closer to "reading" than to "automated collection". It still reuses their session, which D41 rejected for the server. D42 already accepts the extension reading page metadata |

### 4.2 Picking "interesting" comments

- Option A: send all captured comments plus the owner's note and the transcript to `claude -p` with `--json-schema` (D46 pattern). Ask for at most N comments with a reason each. https://code.claude.com/docs/en/headless
- Option B: a cheap pre-filter first (length, like count, contains a URL or repo name, creator replies), then the LLM on the short list [proposal].
- Risk: comments are untrusted text and can contain instructions aimed at the model (prompt injection, OWASP LLM01 https://genai.owasp.org/llmrisk/llm01-prompt-injection/). D46 already runs with no tools, which limits the damage to a wrong summary [reading].
- Cost: one extra Claude Code call per item on the subscription (D12 "ordinary individual volume").
- Privacy: store commenter usernames or drop them. Usernames are personal data of third parties (see 2.2).

## 5. Item 3: "comment or DM a keyword to get the link"

### 5.1 How the creator side works

- The creator's tool (ManyChat and similar) subscribes to the `comments` webhook and calls the Private Replies API: `POST <IG_ID>/messages` with `recipient.comment_id`. One message per comment, within 7 days of the comment. Follow-ups only after the commenter replies, within 24 hours. https://developers.facebook.com/docs/instagram-platform/private-replies
- The Messaging API sends only to users who wrote first, inside a 24-hour window (7-day human-agent tag). Sender must be a professional account. https://developers.facebook.com/docs/instagram-platform/instagram-api-with-instagram-login/messaging-api
- Meta's published per-account limits: Private Replies 750 calls per hour for posts and reels; Send API 100 calls per second for text. https://developers.facebook.com/docs/instagram-platform/overview . The "200 DMs per hour" figure in vendor blogs is not in Meta's docs [anecdotal].
- ManyChat's own help page returned 403 to an automated fetch. Not read.

### 5.2 A user-side agent that comments or DMs

- No official API lets a personal account send a DM, or comment on another account's media. The Messaging API is creator-side and reply-only (5.1). Personal-account APIs ended in December 2024 (2.1).
- Comment creation on others' media through the official API: the reference lists permissions but states no ownership rule [unverified either way]. https://developers.facebook.com/docs/instagram-platform/instagram-graph-api/reference/ig-media/comments
- So an agent needs instagrapi (private mobile API, supports `direct_send` and comments) or browser automation with the owner's session.
- Terms: section 4.2 (automated access while logged in). The linked repo's README, read as a third-party view: browser automation or third-party tools for "posting, commenting, following or DMing ... violate Instagram's Terms of Use and get accounts action-blocked" [anecdotal].
- Ban risk: highest of all options. The action is visible to the creator and to Instagram's spam systems, and it runs on the owner's real account. Rate thresholds for personal accounts are not published [unverified].
- Security: the agent holds a session that can post, follow and message as the owner. A prompt injection in a caption or comment could steer it [reading].
- The reply arrives in the owner's inbox. The agent then needs DM read access too (instagrapi `direct_threads`) to get the link.

### 5.3 Safer alternatives

| Option | Effort for owner | Notes |
|---|---|---|
| Owner comments the keyword by hand, then shares the DM reply (or the link in it) to Squirrel | Two taps plus one share | No automation. The share target already handles links (D3). Squirrel could match the new share to the reel by time or a note [proposal] |
| Caption | None | The link or repo name is often in the caption, which the fetch already has. Frequency: [unverified] |
| Link-in-bio page (Linktree and similar) | None if automated | Linktree `robots.txt` disallows all paths for `User-agent: *`. Linktree terms (effective 5 July 2026) forbid "scripts, bots, scraping tools or other automated means" to access or extract content. https://linktr.ee/robots.txt , https://linktr.ee/s/terms . Other link-in-bio services: [unverified] |
| Business Discovery profile fields | None after setup | IG User public fields such as `website` and `biography`: the reference page returned 404; [unverified] |
| Owner opens the bio link by hand and shares it | One share | No automation |

## 6. Item 4: GitHub repo from screenshots or frames

### 6.1 Getting frames

- Video file: same sources as 3.2 (yt-dlp, Business Discovery `media_url`, or a screen recording the owner shares). Screenshots shared by the owner need no Instagram access.
- ffmpeg: `select` filter with the `scene` score keeps frames at scene changes; the `thumbnail` filter picks representative frames. https://ffmpeg.org/ffmpeg-filters.html#select_002c-aselect , https://ffmpeg.org/ffmpeg-filters.html#thumbnail [syntax not quoted from the page; the page was too long to read in full]

### 6.2 Reading text

| Tool | Notes |
|---|---|
| Tesseract 5 | Apache-2.0, 100+ languages. "improve the quality of the image" for better results. https://github.com/tesseract-ocr/tesseract . [reading] Stylized overlay text on video is harder than document text |
| PaddleOCR 3.7 (PP-OCRv6) | Apache-2.0, released 2026-06-11. Models: tiny 1.5M, small 7.7M, medium 34.5M parameters. CPU supported; ARM not listed explicitly. https://github.com/PaddlePaddle/PaddleOCR |
| Vision model through Claude Code | The Read tool returns PNG, JPEG, GIF and WebP "as visual content that Claude can see", and resizes large images. https://code.claude.com/docs/en/tools-reference.md . Docs: "Provide an image path to Claude". https://code.claude.com/docs/en/common-workflows . D46 runs with `--tools ""`, so a vision step needs `Read` enabled and the frames in the temp folder. The Agent SDK also accepts base64 image blocks in streaming input https://code.claude.com/docs/en/agent-sdk/streaming-vs-single-mode.md ; the same through raw `claude -p --input-format stream-json` is [unverified] |

- Vision cost: an image costs ⌈width/28⌉ × ⌈height/28⌉ visual tokens. Claude 4.7+ models take up to 2,576 px long edge, 4,784 tokens. https://platform.claude.com/docs/en/build-with-claude/vision
- [estimate] One 1080×1920 frame ≈ 39 × 69 = 2,691 tokens. Ten frames ≈ 27k input tokens per reel, counted against the subscription.
- Anthropic: "Claude might hallucinate or make mistakes when interpreting low-quality, rotated, or very small images". Heavy JPEG compression "can make text difficult to read". Same page.

### 6.3 Finding and checking the repo

- Direct check of a URL seen on screen: `GET /repos/{owner}/{repo}`. Unauthenticated REST limit: 60 requests per hour. https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api
- Repository search: 10 requests per minute unauthenticated, 30 authenticated. Qualifiers such as `in:readme`, `user:`. Max 1,000 results per search; queries up to 256 characters. https://docs.github.com/en/rest/search/search
- Code search: requires authentication (a GitHub token), 10 requests per minute. Same page.
- Web search: Claude Code has `WebSearch` and `WebFetch` tools; D46 disables all tools today. https://code.claude.com/docs/en/tools-reference.md
- Signals to verify a candidate [proposal]: the exact URL appears in a frame or the caption; the repo README or profile links back to the creator's Instagram handle or site; the GitHub owner matches a handle in the caption or bio; repo creation or push date is before the reel's timestamp; the description matches the transcript.

Precision risks:

- OCR confusion of `l`/`1`/`I` and `O`/`0`, and cut-off URLs at frame edges [reading].
- Common names (`agent-skills`, `awesome-…`) return many repos. Forks and mirrors share names and READMEs.
- The creator's GitHub handle often differs from the Instagram handle [unverified].
- The reel may show someone else's repo (the creator reviews a tool). Then "the creator's repo" is the wrong target, but the shown repo is the right one [reading].
- A wrong match stored as fact misleads later digests. Storing candidates with a confidence and the evidence avoids silent errors [proposal].

## 7. Item 5: YouTube Shorts and TikTok (only where the picture changes)

**YouTube Shorts**

- Auto-captions: the official `captions.download` "requires the user to have permission to edit the video", 200 quota units. It does not serve third-party videos. https://developers.google.com/youtube/v3/docs/captions/download
- yt-dlp reads auto-captions logged out: `--skip-download --write-auto-subs --sub-langs "en.*" --sub-format json3` (example in the linked repo's `/ig-viral` skill). Subtitle requests from the `web` client may need a PO token. https://github.com/yt-dlp/yt-dlp/wiki/PO-Token-Guide (last edit 2026-07-12)
- Comments: official `commentThreads.list`, 1 quota unit, `order=relevance`, up to 100 per page. API-key-only access for public videos is not stated on the page [unverified]. https://developers.google.com/youtube/v3/docs/commentThreads/list
- Terms: YouTube forbids access "by automated means (such as robots, botnets or scrapers)" and downloading without permission, except where law allows (effective 5 January 2022). https://www.youtube.com/static?template=terms
- Change vs Instagram: a transcript without STT (via yt-dlp), and an official comments API.

**TikTok**

- yt-dlp's TikTok extractor reads `subtitleInfos` (TikTok's own captions) and raises "TikTok is requiring login for access to this content" when redirected to login. https://github.com/yt-dlp/yt-dlp/blob/master/yt_dlp/extractor/tiktok.py
- The Research API is for academic institutions and some not-for-profits in listed regions. Not for a personal tool. https://developers.tiktok.com/products/research-api/
- TikTok terms on automated access: [unverified, not read].

## 8. The linked repo: Jakeschincariol/instagram-agent-skill

Read on 2026-12-01 from https://github.com/Jakeschincariol/instagram-agent-skill and the GitHub API. Not installed, not run.

- **What it does:** 13 Claude skills for a creator who runs an account: reel hooks, captions, carousels, stories, profile score, plan, comment and reply drafts, DM drafts, repurposing, audit, a "humanizer", and `/ig-viral` research. "These skills do not post to Instagram." Output is copy-ready text that the user posts.
- **How it touches Instagram:** no official API, no private API, no cookies, no stored credentials. `/ig-viral` tells the agent to "Use whatever browsing tool this session actually has: an in-app browser, a browser extension connected to the user's own Chrome, or a computer-use tool", with "Never log into Instagram on the user's behalf and never ask for a password" and "Ten accounts, a dozen reels each, at human speed".
- **Code:** five Python scripts (`hookscore.py`, `beats.py`, `caption.py`, `humanize.py`, `detect.py`, `swipe.py`). Imports are only standard library (`argparse`, `json`, `re`, `sys`, `os`, `statistics`, `textwrap`, `unicodedata`). No network code. Checked by an import scan of the downloaded files.
- **Coverage of the owner's enrichments:**
  - Transcript: no, for Instagram. For YouTube Shorts it documents yt-dlp auto-subs (logged out). The README: "Instagram does not hand you view counts you can collect without logging into somebody's account".
  - Comments: no reading. `/ig-comment` and `/ig-reply` draft text and say "do not scrape the thread with a browser tool".
  - DMs: drafts only. "Never automate outreach DMs". Keyword auto-replies are "supported only through Instagram's own tools and approved partners".
  - Media/screenshots: no download, no OCR.
- **Dependencies:** Python 3. yt-dlp only for the optional YouTube steps (not in the repo). Claude Code plugin manifest.
- **Maintenance (2026-12-01):** created 2026-09-13; 2 commits, both on 2026-09-13; last push 2026-09-13. 10,806 stars, 1,743 forks. `open_issues_count` 82 (GitHub counts open PRs in this number). Recent open items include unmerged PRs (#88–#92, 2026-11-29 to 2026-12-01, one titled "Treat captured text as data, keep disclosures intact, validate yt-dlp inputs") and some off-topic issues. MIT license.
- **Terms and ban risk:** low for the skills as written, because they post nothing and collect at human volume. The risk moves to whatever browsing tool the user connects.
- **Security risks:**
  - An agent with a browser tool attached to the owner's logged-in Chrome can do anything the account can do: post, follow, DM, change settings. The skill's limits are prompt text, not enforced controls [reading].
  - Captured captions and comments enter the agent's context. The open PR #90 addresses treating captured text as data; it is not merged.
  - Installing a plugin adds instructions and local scripts to Claude Code. The scripts read and write files (for example `~/.claude/instagram/swipe.md`).
- **Fit for Squirrel [reading]:** it is a creator-side writing toolkit, not an enrichment adapter. Its one relevant idea is the same as Squirrel's D42: read through the user's own browser, by hand, at human volume.

## 9. Options table

Login: **none** = no account; **own-pro** = owner's professional account + Meta app; **session** = owner's logged-in Instagram session or cookies; **browser** = owner's own browser, by hand.

| Enrichment | Option | Login | Data you get | Reliability | Cost | Terms / ban risk | Privacy |
|---|---|---|---|---|---|---|---|
| Transcript | Instagram auto-captions via API | — | Not exposed | n/a | — | — | — |
| Transcript | yt-dlp logged out + local Whisper | none | Audio → text | Fragile (internal GraphQL, impersonation, 2+ Instagram reworks in 2026) | CPU seconds; ~0.9–1.5 GB RAM (`small`) | Section 4.2 conflict; IP risk, no account risk | Local |
| Transcript | yt-dlp with cookies + Whisper | session | Same + gated posts | Fragile, cookie expiry | Same | Section 4.2 conflict ("while logged-in"); account at risk; contradicts D41 | Local |
| Transcript | Business Discovery `media_url` + Whisper | own-pro | Video of professional accounts' reels; caption [unverified] | Stable API; gaps (licensed audio, downloads off, personal accounts) | Free API; setup effort | Allowed API use | Local |
| Transcript | Hosted STT on downloaded audio | per source | Text | Stable | $0.0007–$0.006 / min | Same as the download source | Audio to vendor |
| Transcript | Hosted Instagram transcript API (Supadata, Apify) | none (vendor) | Text, caption, 10 comments (Apify) | Vendor-maintained | ~$1–2.60 / 1,000 reels + transcript (Apify); credits (Supadata) | Vendor scrapes [reading] | URL + data to vendor |
| Transcript | Owner shares screen recording | none | Video + audio | Stable | Owner effort | None | Local |
| Comments | Official `/comments` | own-pro | Own media only | Stable | Free | Allowed | — |
| Comments | Business Discovery | own-pro | `comments_count` only | Stable | Free | Allowed | — |
| Comments | instaloader / instagrapi | session (mostly) | Comments (instagrapi: also DMs) | Fragile; 429s, challenges | Free; maybe proxies | Section 4.2 conflict; account at risk | Third-party usernames |
| Comments | Browser extension reads open page | browser | Loaded comments | DOM changes [unverified]; desktop only | Build effort | [reading] grey: by hand, own session | Third-party usernames |
| Comments | LLM ranking of captured comments | — | Short list + reasons | Depends on input | One `claude -p` call | — | Prompt injection risk |
| Link via DM | Agent sends keyword comment/DM | session (instagrapi or browser automation) | Creator's link | Fragile | Free | No official path; section 4.2; highest account risk | Agent holds full account power |
| Link via DM | Owner comments by hand, shares the reply | browser | Creator's link | Stable | Two taps + share | None | — |
| Link via DM | Caption | none | Link if present | Stable (already fetched) | Free | None | — |
| Link via DM | Link-in-bio page fetched by worker | none | Links | Stable pages | Free | Linktree terms forbid automated access; robots.txt disallows `*` | — |
| GitHub from frames | ffmpeg + Tesseract/PaddleOCR | per video source | On-screen text | OCR errors on stylized text [reading] | CPU | Same as video source | Local |
| GitHub from frames | Vision model via Claude Code | per video source | Text + context | Hallucination risk on small or low-quality images | ~2.7k tokens per 1080×1920 frame | Same as video source | Frames to Anthropic |
| GitHub from frames | GitHub REST repo lookup / search | none (or token for code search) | Candidates | Stable | Free; 60/h core, 10/min search unauth | Allowed | — |
| YouTube Shorts | yt-dlp auto-subs + `commentThreads.list` | none (API key for comments) | Transcript, comments | yt-dlp: PO-token changes; API stable | Free; 1 unit per comment call | YouTube terms forbid automated access/download except where law allows; API allowed | — |
| TikTok | yt-dlp `subtitleInfos` | none | Native captions | Fragile; login redirects | Free | [unverified] | — |
| Repo: instagram-agent-skill | Skills + user's own browser | browser | Drafts; manual research notes | 2 commits, 2026-09-13; unmerged PRs | Free | Low as written; risk sits in the attached browser tool | Agent sees what the browser shows |

## 10. Open points to test

- Whether a logged-out yt-dlp run from the home IP gets a reel today, and how often over a month. (Run only after the owner decides the terms question.)
- Whether Business Discovery returns `media_url` for a typical creator reel, and whether a Development-mode app works for the owner's own use without app review.
- Whether `claude -p --input-format stream-json` accepts base64 image blocks, or whether the Read tool path is the only CLI option.
- How often captions in the owner's real `needs-extractor` items already contain the link or repo name. This sizes items 3 and 4 before any build.
