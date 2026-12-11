# Email forward as a capture client: options

> History note (D87): this document is a dated snapshot written when the base OS was Alpine. Alpine, `apk`, OpenRC and musl references below are history. The base OS is now Ubuntu 24.04 LTS (DESIGN.md D87).

Date: 2026-12-02. Issue: #43. Scope: options note only. No code or contract change. The owner decides; this note picks no option.
Labels: **[repo]** = checked in this repo (file:line, at `6e605b9`). **[source]** = read in a primary source (named). **[check]** = run on 2026-12-02. **[assumption]** = not verified.
Related: [capture-ux.md](capture-ux.md), [harvesting-agent.md](harvesting-agent.md) (also needs a non-browser caller of the Capture API).

## 1. What the ticket asks

Capture from a mail client without the PWA. The owner forwards or sends a mail, and Squirrel saves an item. DESIGN.md lists "email forward" as Parked, unblocked by "a need". The ticket asks three things: an inbound mail path on the self-hosted LXC, a sender allow-list on immutable ids, and how a mail maps to url + note. The owner has not stated a need yet. That is the first question (section 7).

## 2. Facts in this repo that decide the options

- **The Capture port takes one JSON body.** Fields: `schemaVersion`, `id` (UUID, client-made), `url`, `title`, `text`, `note` (max 2000), `capturedAt`, `client`, `tags`. `docs/capture-contract.md:115-127`. [repo]
- **`client` is a free string** ("client id and version", for example `pwa/1`). The validator only checks it is not blank. `docs/capture-contract.md:127`, `src/Squirrel.Core/CaptureValidator.cs:123-126`. So a new client id such as `email/1` needs no code. [repo]
- **Limits:** title 1000, text 20000, note 2000 characters. `CaptureValidator.cs:13-15`. A body over 1 MiB gets 413. `RequestGuards.cs:12`. [repo]
- **URL resolution is server-side**: `url`, else the first http(s) URL in `text`, else in `title`, else 400 `no-url`. `docs/capture-contract.md:134-141`, `UrlResolver.cs:9-10`. [repo] A mail body can go in `text` as is.
- **The `id` makes a retry safe.** An email path has a natural id source: the `Message-ID` header. A UUID derived from it (for example a name-based UUID) would make a redelivered mail a no-op (200, nothing changed). `docs/capture-contract.md:121`, `CaptureService.cs:28-32`. [repo; the derivation is a design idea, not tested]
- **Auth is a login cookie only.** `AddCookie` with name `squirrel.auth`, `SameSite=Lax`, 90 days. `src/Squirrel.Api.Web/SquirrelAuth.cs:41-48`. The `/api` group runs `AllowList.Check(SquirrelAuth.Caller(context.User))` and answers 401 or 403. `RequestGuards.cs:41-47`. A grep for `Bearer` in `src/Squirrel.Api.Web` finds nothing. So no machine caller can use `/api` today. [repo; same finding as harvesting-agent.md]
- **Identity enters shared code only as `(provider, userId)` from the host.** The allow-list matches exact, case-sensitive pairs. `AllowList.cs:33-50`, D25, D35, `docs/capture-contract.md:44-64`. CLAUDE.md: never authorize on email or user name. [repo]
- **CSRF check:** a request with an `Origin` header must be this site or a configured extension origin. A request with no `Origin` and no `Sec-Fetch-Site` passes ("not from a browser"). `RequestGuards.cs:77-87`. So a server-side caller is not blocked by this check. Only the cookie blocks it. [repo]
- **No inbound ports today.** The firewall accepts only nginx to the app port, plus replies. `deploy/proxmox/install/squirrel-install.sh:259-281`, D33. nginx and a Cloudflare Zero Trust tunnel front the one hostname (D27). [repo]
- **Outbound is allowed to public addresses.** Only DNS, DHCP and loopback are accepted by name. Private, link-local and multicast ranges are rejected. `squirrel-install.sh:259-281` (INST-3). An outbound connection to a public IMAP server is not blocked by that ruleset. [repo; not run on a real LXC: **[assumption]** that TCP 993 outbound works there]
- **Azure is capture-only** (D47). The Functions host has the same Capture endpoints (`src/Squirrel.Api/CaptureFunctions.cs`). Anything that runs a mail poller or a pipeline step belongs to the self-hosted target. [repo]
- **Migrations:** the Capture item shape needs no change for any option below unless the owner wants a stored `source` or sender field (section 6). If so, expand/contract applies (CLAUDE.md, D31). [repo]

## 3. The cheap check: how the URL rule handles mail text

I ran `UrlResolver.FindFirst` (a throwaway console app in the session scratchpad, referencing `Squirrel.Core`, .NET 10.0.404) on four inputs. [check]

| Input | Result |
|---|---|
| `Look <https://example.com/a?b=1> nice` | `https://example.com/a?b=1%3E` |
| `https://example.com/a>` | `https://example.com/a%3E` |
| `[link](https://example.com/x)` | `https://example.com/x` |
| `Begin forwarded message:\nhttps://example.com/p.` | `https://example.com/p` |

Finding: a URL in angle brackets keeps the closing `>` and gets stored as `%3E`. Plain-text mail often wraps links in `<...>` (RFC 3986 appendix C describes this form; **[assumption]** that this is common in the owner's mail). The trailing-character rule does not strip `>` (`UrlResolver.cs:44-63`; the pattern is `https?://\S+`, line 67). This is a gap in the shared rule. It also affects any other client. A fix is a contract change first (`docs/capture-contract.md:134-141`). Options for the fix are in section 7.

I did not run a mail server or a real inbound test. Nothing here was run against a real mailbox or a Cloudflare account.

## 4. How a mail maps to a capture

Common to all options. The mapping runs in the receiving part, not in Core. Core already takes `text`.

| Capture field | From the mail | Note |
|---|---|---|
| `id` | UUID from `Message-ID` (or a random UUID) | Derived: a redelivery cannot double-save. Random: it can. |
| `url` | none, or a URL the owner puts first | Leave empty so the server resolves from `text`. |
| `title` | `Subject` | Cut to 1000 by the server. A "Fwd:" prefix may need stripping (assumption: client-side choice). |
| `text` | plain-text body, or HTML converted to text | Cut to 20000. The server finds the first URL. In a forward, the first URL may be in the footer or in the quoted header, not the link the owner meant. |
| `note` | the owner's own lines above the forwarded block | Needs a rule to split "my words" from "the forwarded part" (section 7, question 4). Max 2000. |
| `tags` | none, or subject hashtags / plus-address (`save+reading@...`) | Needs the tag rules in the contract. The server normalizes. `docs/capture-contract.md:164-207`. |
| `capturedAt` | `Date` header or receive time | `Date` is sender-set. **[assumption]** receive time is safer. |
| `client` | `email/1` | Free string. |

Limits to design for: attachments (drop them; no content store write on the Capture path), mail with no URL (400 `no-url`; the receiver must decide: reply, drop, or save as a note — the contract has no "note only" item, so this needs a contract change), and HTML-only mail.

## 5. Options for the inbound path

### Option A: poll an IMAP mailbox from the LXC (outbound only)

- **What:** a small worker process on the LXC logs in to a mailbox the owner already has (or a new one), reads new mail, calls Capture, then marks or moves the mail. IMAP IDLE lets the server push "new mail" to the client. RFC 2177 says the client should re-issue IDLE at least every 29 minutes, so it can poll at about half-hour intervals. [source: RFC 2177, read 2026-12-02] A plain poll every few minutes also works.
- **Inbound ports:** none. Outbound TCP to the mail host only. The existing ruleset allows public addresses (section 2). Mail host and TLS port **[assumption]**.
- **Changes in this codebase:**
  - A new host or a new `BackgroundService` in `Squirrel.Worker`. Self-hosted only (D47). Azure gets nothing.
  - **A way to call Capture without a cookie.** Two choices: (i) the poller calls `CaptureService` in process (no HTTP, no auth hop; the host maps the allowed sender to an identity), or (ii) a new machine credential on `/api` (question 5). Choice (i) needs no contract change for auth.
  - Config: mailbox host, user and secret from environment variables (CLAUDE.md: no secrets in files). Installer prompts in `deploy/proxmox/install/squirrel-install.sh`.
  - A new adapter-like seam for "mail source" so the poller is testable with a fake. Contract: `docs/capture-contract.md` gets a `client` value and the mapping from section 4.
  - No migration.
- **Sender allow-list:** see section 6. The mailbox is private to the owner, so the risk is mail from other senders reaching it.
- **Cost:** a mailbox (free if the owner has one; a dedicated one costs a few euros a month **[assumption]**), plus one process on a 4 GB LXC (D32). Lowest infrastructure cost of the four.
- **Risks:** mailbox credentials on the LXC (an app password or OAuth refresh token **[assumption]**; some providers have retired plain passwords for IMAP — not checked); delay of minutes; the poller owns "mark as read or move", so a crash between Capture and mark can re-read the mail (safe if `id` is derived from `Message-ID`).
- **Rules out later:** nothing hard. It keeps no public address, so it leaves D27 and D33 unchanged.

### Option B: Cloudflare Email Routing + Email Worker, posting to Squirrel over HTTPS

- **What:** the owner points a domain's MX at Cloudflare (or uses a subdomain). An Email Worker's `email()` handler receives each mail. It parses the MIME (the docs suggest `postal-mime`), and POSTs a Capture body to the Squirrel hostname through the existing tunnel. [source: Cloudflare Email Service docs, "Workers API", dateModified 2026-11-30, read 2026-12-02]
- **Facts from the docs:** `ForwardableEmailMessage` has `from` (envelope sender), `headers`, `raw` (single-use stream) and `rawSize`. Routing limits show 25 MiB for message size. On the Workers Free plan, complex handlers can hit CPU limits (`EXCEEDED_CPU`); the paid plan avoids that. When Cloudflare is the receiving MX, it checks SPF, DKIM and DMARC before it calls the Worker and prepends an `Authentication-Results` header. The docs warn: do not read that header through `headers.get`; parse the first field from `raw` and check `authserv-id` is `mx.cloudflare.net`; and use the DMARC result for From alignment. [source: same pages]
- **Inbound ports:** none new. The Worker calls the existing HTTPS hostname. (D27 already says Cloudflare must not put Access in front of `/api`; a Worker call is a different case and needs its own credential.)
- **Changes in this codebase:**
  - **A machine credential on `/api`** (question 5). Cookie auth cannot be used by a Worker. This is the main change: contract first (`docs/capture-contract.md` auth section), a new guard in `RequestGuards.cs`, a new config key, and a test that a forged credential gets 401 (as D25 requires for the header).
  - A Worker script (new folder, JavaScript). A new deploy target outside the Proxmox installer.
  - Shared code stays target-neutral if the credential check lives in the host. The Functions host would need the same rule or would reject it (D47 does not forbid it, since it is capture).
  - No migration.
- **Sender allow-list:** the Worker can check `message.from` and the DMARC result before it posts. The envelope sender is not an immutable id (section 6).
- **Cost:** a domain the owner controls **[assumption]**; Cloudflare Email Routing price and the Workers plan were not checked here. The docs say the free plan can hit CPU limits.
- **Risks:** a public MX for the owner's domain (spam and abuse land on the Worker); a long-lived secret sits in Cloudflare; a second runtime (Workers) outside this repo's deployment; MIME parsing in an untrusted-input path.
- **Rules out later:** ties the capture path to Cloudflare. D27 already uses a Cloudflare tunnel, so that is a smaller step than it would be for others.

### Option C: a third-party inbound-parse webhook (Mailgun, Postmark, SendGrid style)

- **What:** the provider owns the MX and POSTs a parsed mail (JSON or multipart) to a public URL on Squirrel. Same shape as option B without a Worker script.
- **Changes:** the same machine credential as B, plus a new endpoint that reads the provider's payload (a new body shape on a new route, not on `POST /api/captures`). Provider signature checks are provider-specific. **[assumption]** I did not read any provider's docs for this note.
- **Cost / risks:** a paid or limited-free provider account **[assumption]**; a vendor payload format in your contract surface; the same public-MX risks as B. It adds a vendor that B's Cloudflare account may already cover.
- **Rules out later:** ties the endpoint to one vendor's payload.

### Option D: direct SMTP on the LXC (own MX)

- **What:** run an SMTP server on the LXC and publish an MX record to it.
- **Changes:** opens an inbound port, which breaks D33 ("only nginx to the app port") and the one-hostname rule in D27 (SMTP cannot pass through an HTTP tunnel). A new firewall rule, a mail daemon in the Alpine package set, spam handling, TLS certificates for the MX host.
- **Cost / risks:** the highest. Many home ISPs block inbound port 25 **[assumption: not checked for the owner's line]**; open-relay and spam risk; deliverability and DNS records. 
- **Rules out later:** contradicts the current hardening decisions. Listed so the owner can strike it.

### Option E: no mail path in Squirrel; the owner's mail client shares a link instead

- **What:** the need is "capture from a mail client without the PWA". The extension and PWA already take a URL or text. A mail client on a phone can share a link to the PWA (share target, D43 era) and a desktop mail client can open a link in a browser with the extension (D56). So "do nothing" is an option if the owner means only that.
- **Changes:** none, except the `>` fix in section 3 if the owner copies links from plain-text mail.
- **Cost / risks:** no new infrastructure. It does not cover "forward a whole mail with my note", and it needs the PWA or the extension.
- **Rules out later:** nothing. The owner can still pick A–C later. I did not verify that the owner's mail client can share to the PWA **[assumption]**.

## 6. Sender allow-list on immutable ids (all mail options)

The ticket asks for this. What is verified, and what is open:

- The repo rule is `(provider, userId)` with exact match. `AllowList.cs:33-50`, D35. A mail has no such pair. The envelope sender and the `From` header are claims by the sender, and either can be forged unless SPF, DKIM and DMARC pass. [source: Cloudflare docs above say an SPF or DKIM pass alone does not show alignment with the `From` domain; use DMARC.]
- **Option A (own mailbox):** the receiving mailbox is the owner's. Whoever can deliver mail to it can send "captures". The check should be: DMARC pass on the owner's own sending address, and the mailbox itself being private (a secret address, or a plus-address with a random token). The token acts as a shared secret, not as an immutable id. **[assumption]** whether the owner's mail host adds an `Authentication-Results` header that is safe to trust was not checked.
- **Options B and C:** the Worker or provider may verify DMARC. A random token in the recipient address (`save-<token>@...`) is the common second factor **[assumption: pattern seen in other bookmark services; not checked in a primary source]**.
- **Mapping a sender to an identity:** the self-hosted allow-list holds `github:12345678` style entries. A mail sender is a mailbox. To stay inside D35 the owner would configure an explicit pair: for example "mail from `x@y` (DMARC pass) acts as `github:12345678`". That pairing is a new config key. Authorization stays on the immutable id after the mapping, and the email address is only the credential for the mapping. This is a decision for the owner (question 3). It is arguably the weakest point against CLAUDE.md ("authorize on immutable ids, never on email"), so the note flags it.
- A mail from an address not in the mapping should be dropped without a reply, so the address is not a spam oracle **[assumption: design choice]**.

## 7. Questions for the owner

1. **Is there a need?** The ticket's PR proof allows closing the issue if not. Options: (a) close; (b) option E (no mail path), with only the `>` fix; (c) pick a mail path below. Trade-off: every mail path adds a credential and a process to a personal app that has no inbound surface now.
2. **Which inbound path?** A (IMAP poll; no new public surface; mailbox credentials on the LXC; minutes of delay), B (Cloudflare Worker; near real time; a public MX and a machine credential on `/api`), C (vendor webhook; like B with a vendor payload), D (own SMTP; breaks D33 and D27). The note picks none.
3. **Who is the sender, in allow-list terms?** (a) One mapped address acts as one `(provider, userId)` (a new config key; the address is a credential only); (b) a secret recipient token only; (c) both. Trade-off: (a) keeps the D35 rule and needs DMARC to pass; (b) is simpler but a leaked address lets anyone save items.
4. **How does a mail map to url + note?** Options: (a) whole body to `text`, no note; (b) text above the forwarded block is the note, the rest is `text`; (c) first line is the note. Also: what to do with a mail that has no URL (drop, or a contract change to allow note-only items)? And attachments (drop, or later content store work, which D47 keeps self-hosted)?
5. **Does a machine credential on `/api` get built?** Needed for B and C, and for the harvesting agent ([harvesting-agent.md](harvesting-agent.md)). Needs a contract change first. Option A can avoid it by calling `CaptureService` in process. Trade-off: one shared machine credential serves several clients, but it is a new secret and a new attack surface.
6. **Fix the `>` gap in `UrlResolver`?** (a) Strip a trailing `>` (and a leading `<`) in the contract rule; this changes stored URLs only for inputs that end in `>`. (b) Leave the rule and have the mail receiver clean the text. Trade-off: (a) fixes it for every client, but it is a contract change and the extension and PWA share the rule (`docs/capture-contract.md:134-141`, the client resolves URLs for display too).
7. **Should an email-captured item be marked?** `client` is `email/1` and is already stored (`docs/capture-contract.md:439`). A separate stored `source` or sender field would need an expand migration (CLAUDE.md). Probably not needed.

## 8. PR proof

Not applicable: this change is a docs-only options note. Nothing user-facing or externally visible changes. The cheap check in section 3 was run locally and its output is in the table above.
