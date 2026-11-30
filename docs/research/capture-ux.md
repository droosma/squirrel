# Capture UX research: tags, notes, metadata, desktop capture

Date: 2026-11-29. Scope: research only. No code or contract changes.
Labels: **[anecdotal]** = forum post, review or blog. **[unverified]** = not checked against a primary source. **[proposal]** = my suggestion, not a finding.

## 1. Summary

- **Works:** save first, enrich later. Every strong tool makes the save safe in one tap, and tags are optional.
- **Works:** one-tap suggestions from your own tag history. Shown tags get reused, which limits tag sprawl.
- **Works:** edit and organize later. Research on email shows filing at capture costs time and search does most refinding.
- **Works:** cheap rules (same domain, URL pattern) and AI that picks from your existing tags only.
- **Does not work:** free AI tagging. It invents near-duplicates ("AI" vs "Artificial Intelligence") and users call it "random".
- **Does not work:** forms that block the save, or slow share sheets. Tags typed during a slow share get lost.
- **Does not work:** relying on autofocus on Android. Chrome does not open the keyboard without a tap on the page.
- **Does not work:** server-side previews for Instagram and Reddit. Use the shared title instead.
- **Desktop:** a bookmarklet is the cheapest path. A desktop share target exists for installed PWAs, but the Windows flow is not verified.

Baseline (from `web/note.js`, `web/list.js`, `web/lib/sync.js`): the service worker already stores each share in IndexedDB before the note page opens (D11). The note page has a note field only. After sync, the note cannot change. The list filters on `status` and `sourceType` only.

## 2. Findings

### Q1. Capture flow in leading tools

- **Raindrop.io:** the share sheet opens a form: collection, tags, Save. Notes come later on the edit screen. Title, description and thumbnail "are grabbed from the page automatically". https://help.raindrop.io/bookmarks.md
- Raindrop has a separate mobile "Save automatically" setting that skips the form. https://help.raindrop.io/changelog/android.md
- Raindrop Pro shows AI collection and tag suggestions above the fields (2024). Since Feb 2025, "your own tags and newly suggested tags are now visually distinguished". https://help.raindrop.io/changelog/android.md
- Raindrop: one collection per bookmark, many tags. Rename or delete of a tag "applies to every bookmark that uses it". https://help.raindrop.io/tags.md
- **Pocket** (shut down July 2025): after a share, floating "Quick Save Actions" offered a Tag button for a few seconds, then vanished. https://thenextweb.com/news/pocket-android-gets-quick-save-actions-lets-tag-share-content-moment-find , https://support.mozilla.org/kb/tagging-in-pocket-for-android
- **Instapaper** Android 6.0 (Oct 2024): the save flow supports tags, folder and archive. https://apkmirror.com/apk/instant-paper-inc/instapaper/instapaper-6-0-release
- **Readwise Reader:** a note at save time through a speech-bubble icon on the save screen. Tags in the Android share sheet are mentioned only in a changelog [unverified]. https://docs.readwise.io/reader/docs/faqs/highlights-tags-notes
- **Matter:** the iOS share extension saves faster, takes a note, and can archive directly. The demo shows tags. https://www.getmatter.com/updates/matter-for-ios-new-share-extension
- **Karakeep:** share = instant save ("Hoarded!"). Tags and lists come after, through a "manage" button, or from AI. https://github.com/karakeep-app/karakeep/discussions/1467
- An open Karakeep request (Dec 2025) asks for manual tags in the share flow, because editing afterwards is "a different flow entirely". https://github.com/karakeep-app/karakeep/issues/2212
- **Linkwarden:** AI tagging can generate tags or assign from a predefined list (2.9). Version 2.10 can tag existing links and "auto-categorize links into existing tags". https://docs.linkwarden.app/Usage/ai-tagging , https://linkwarden.app/blog/releases/2.10
- **Readeck** Android: share = "a lightweight bottom sheet with an auto-submit timer". Offline adds are queued. https://codeberg.org/readeck/readeck-android
- **Wallabag:** rule-based tagging rules run on every new entry, with variables such as `domainName`, `readingTime`, `title`, `url`. https://doc.wallabag.org/user/configuration/tagging_rules/
- **Obsidian Web Clipper:** templates are picked by URL prefix, regex or schema.org type. Variables include `{{title}}`, `{{description}}`, `{{domain}}`, `{{image}}` and LLM prompt variables. https://obsidian.md/help/web-clipper/templates , https://obsidian.md/help/web-clipper/variables
- **Notion Web Clipper:** pick a database and Save. Tags and properties are set later inside Notion. https://www.notion.com/help/web-clipper
- **Pinboard:** third-party clients suggest tags from your history and from other users' tags for the same URL. Official bookmarklet behavior [unverified]. https://github.com/rossshannon/pincushion
- **Are.na:** channels only, no tags. One iOS review calls connecting to a channel "slow and unintuitive" [anecdotal]. **Shiori:** not checked.

### Q2. Tags vs categories: evidence

- Golder & Huberman 2006 (Delicious) name three tag problems: polysemy, synonymy and level of detail. "if tags cat and cats are distinct, then a query for one will not retrieve both". https://arxiv.org/abs/cs/0508082
- Same paper: tag sets grow as interests change. A tag first used at bookmark 2500 misses the earlier items, and re-tagging them is "arduous". So bulk re-tagging later has real value.
- Same paper: tags describe topic, type, owner, opinion, self-reference and task (`toread`). The first tag per bookmark is usually the most general one.
- Same paper: Delicious showed the most common tags for a URL. People picked them because a shown tag "does not require time or effort".
- Bollen & Halpin 2009: tag frequency follows a power law with or without suggestions. Suggestions concentrate use on fewer tags. https://arxiv.org/abs/0903.1788
- Sen et al. 2006 (MovieLens): personal habit and the tags the UI shows both shape a user's vocabulary [abstract only]. https://experts.umn.edu/en/publications/tagging-communities-vocabulary-evolution/
- Whittaker & Sidner 1996 (email, via a 2024 review): filing "requires users to anticipate future information needs". Over half of the folders of periodic "spring cleaners" were "failed folders". https://arxiv.org/pdf/2412.12330
- Whittaker et al. 2011 (IBM, via the same review): "Filing and tagging emails incur an up-front cost". Search without folders or tags "dominated refinding" and succeeded more often. https://arxiv.org/pdf/2412.12330
- Counterpoint, Bergman et al. 2008 (files): people browse folders for 56–68% of retrievals and search for 4–15%, even with better search [abstract]. https://www.tau.ac.il/education/muse/publications/101.pdf
- Jones et al. 2005: folders also help people plan and understand a project, not only refind. https://digital.lib.washington.edu/researchworks/handle/1773/2031
- Jones, Bruce & Dumais 2001: people keep web finds in many ways. Email to self adds a reminder and context. https://www.microsoft.com/en-us/research/publication/keeping-found-things-found-web/
- NN/g mobile input checklist: "Is this field absolutely necessary?", "Do you have any good defaults for this field?" (history, frequent values), autocomplete from the first letters. https://www.nngroup.com/articles/mobile-input-checklist/

Reading: for a personal link store, search plus light tags fits the email evidence better than strict folders. Squirrel already has two automatic facets (`sourceType`, `status`).

### Q3. What users complain about

- AI tags make near-duplicates. Karakeep issue #111 (2024) asked to "Force AI to use existing tags". Putting all tags in the prompt "can make the cost of your prompts explode". The fix (2026) uses embeddings to find similar bookmarks and passes their tags to the model. https://github.com/karakeep-app/karakeep/issues/111
- AI tags are "very random and unpredictable", and "tagging is so personal" [anecdotal]. https://forum.cloudron.io/topic/11870/hoarder-now-karakeep-mymind-alternative-the-ultimate-all-in-one-bookmark-and-note-taking-app/19
- No tags at share time: Karakeep #2212, Notion clipper reviews [anecdotal].
- Slow or fragile share sheets: Raindrop Android share "really slow, and sometimes freezes". Tapping Tags during a share closed the app without saving [anecdotal]. https://better.raindrop.io/bugs/p/android-share-menu-function-is-really-slow-and-sometimes-freezes , https://better.raindrop.io/bugs/p/app-exits-when-clicking-tags
- Raindrop iOS fixed "tags could be lost when saving a bookmark too quickly from the share extension". https://help.raindrop.io/changelog/ios.md
- Case duplicates and no merge are common requests in other tools [anecdotal]. https://forums.zotero.org/discussion/comment/425125 , https://www.github.com/Kovah/LinkAce/discussions/688
- The "read-later graveyard": saved items pile up unread [anecdotal]. The "82% never read" figure has no traced source [unverified]. https://glasp.co/articles/save-now-read-never

### Q4. Android share target and PWA

- A share target needs an installed PWA. POST shares reach the service worker, which can store and redirect, so capture works offline. https://developer.chrome.com/docs/capabilities/web-apis/web-share-target
- Chrome Android does not show the keyboard for `autofocus` or `.focus()` "if the user has never clicked on the page". Firefox Android and iOS Safari do the same. https://groups.google.com/a/chromium.org/d/msg/blink-dev/q80uCrMgiTM/nF3mo-7zBAAJ , https://bugzilla.mozilla.org/show_bug.cgi?id=1400878
- So, on the note page, a tap is needed before typing. Tag chips need no keyboard.
- No API returns the user to the source app. A page that calls `window.close()` after save worked for one developer [anecdotal, test on device]. https://kiwix.lema.org/stackoverflow.com_en_all_2023-11/questions/61822974/how-to-exit-my-pwa-after-sending-data-with-web-share-target
- Native apps can float over the source app (Pocket, Readeck). A PWA share target opens a full window.

### Q5. Desktop capture

- MDN data: `share_target` in Chrome desktop 89+, Edge mirrors Chrome, no Firefox or Safari. https://raw.githubusercontent.com/mdn/browser-compat-data/main/manifests/webapp/share_target.json
- Chromium's intent for Share Target Level 2 names Chrome OS only. https://groups.google.com/a/chromium.org/g/blink-dev/c/NDzSW-VlJdg/m/vBzxek5LAgAJ
- Microsoft: "Only installed PWAs can register as share targets", through `share_target`. https://learn.microsoft.com/microsoft-edge/progressive-web-apps-chromium/how-to/share
- Whether a Chrome-installed PWA appears in the Windows share sheet: [unverified]. Sharing the current tab to the Windows share sheet also takes several clicks.
- Bookmarklets: Firefox once blocked them under page CSP. A bookmarklet that only opens a window to the service avoids the CSP problem. https://bugzilla.mozilla.org/show_bug.cgi?id=866522 , https://gist.github.com/kortina/8cbba68393606d1b5bfc3aa0c13eea36
- Extensions: up to four suggested shortcuts, with Ctrl or Alt. `_execute_action` opens the popup. https://developer.chrome.com/docs/extensions/reference/api/commands

### Q6. Light metadata at capture

- The PWA cannot read another site's HTML (CORS). A server must fetch. That server fetch is an SSRF risk: block private ranges and check redirects. https://www.npmjs.com/package/link-preview-js , https://jsr.io/@thegruber/linkpeek
- Raindrop fetches title, description and thumbnail, with "Refresh preview". Obsidian reads them inside the page, because the extension runs there.
- Instagram oEmbed lost `thumbnail_url` and `author_name` (Nov 2025). It is tokenless since Jun 2026, but returns embed HTML, not a title. https://developers.facebook.com/blog/post/2025/04/08/oembed-updates/ , https://developers.facebook.com/blog/post/2026/06/15/tokenless-access-to-meta-oembed-apis/
- Reddit flags datacenter IPs, and unauthenticated `.json` was reported closed in May 2026 [anecdotal]. https://dev.to/tonywangca/why-reddit-blocked-unauthenticated-json-in-2026-and-how-to-still-get-reddit-data-58b9
- Android shares often carry the page title in `title` or `text` (D3). That costs nothing and works offline.

## 3. Comparison

| Tool | Android capture | Tags at capture | Suggestions | Metadata preview | Organize later | Desktop |
|---|---|---|---|---|---|---|
| Raindrop.io | Form, or auto-save setting | Yes | AI (Pro), own tags marked | Title, description, image | Bulk tag edit, rename | Extension |
| Pocket (closed) | Instant + Tag button for seconds | After save | ? | ? | Edit tags | Extension |
| Instapaper | Form (6.0+) | Yes | ? | ? | Folders + tags | Extension |
| Readwise Reader | Save screen | Note yes, tags ? | ? | ? | Tags view | Extension |
| Matter | iOS extension | Note yes | ? | ? | ? | Extension |
| Karakeep | Instant save | No (request open) | AI, now from similar items | Crawled | Manage tags | Extension |
| Linkwarden | Share sheet (app 2025) | ? | AI, new or predefined | Crawled | AI on old links | Extension |
| Wallabag | App share | ? | Rules (domain, length) | Crawled | Tags | Extension (tags) |
| Readeck | Bottom sheet, auto-submit timer | ? | ? | Crawled | Labels, saved searches | Extension |
| Obsidian Clipper | n/a | Template | URL rules, LLM | In-page meta | In vault | Extension |
| Notion Clipper | Pick database | No | No | Page | In database | Extension |
| Are.na | Connect to channel | Channels only | ? | ? | Channels | Extension |
| Squirrel today | Instant local save + note page | No | No | Shared title only | No | No |

"?" = not verified in this pass. The Desktop column for Pocket, Instapaper, Readwise and Are.na comes from general product knowledge [unverified].

## 4. Options for Squirrel

### 4.1 Tags, categories or both

- **A. Flat tags only** (many per item). Cheap at capture, no forced choice. `sourceType` already acts as an automatic category. Risk: sprawl. **Lean: A.**
- **B. One category plus tags** (Raindrop model). Gives a clear home per item, but each capture needs a decision. The email research says that decision rarely pays off.
- **C. Categories only.** Least to build, but one item fits one place only.

Why A: the evidence favors low up-front cost and search. Chips from your own vocabulary limit sprawl. A few pinned tags can act as soft categories later.

### 4.2 When to ask for tags

- **A. On the existing note page**: add a chip row above the note. "Save" stays one tap and tags stay optional. The share is already safe in IndexedDB (D11), so the page is pure enrichment. **Lean: A**, because the page already exists.
- **B. Instant save, then a small "Saved – add tags" screen** (Pocket, Karakeep). Fastest perceived save. A PWA cannot float over the source app, so this is still a full page.
- **C. Only later in the list** ("untagged" inbox). Zero capture cost. Risk: you never return. Combine it with A.
- **D. Auto-submit timer** (Readeck). Conflicts with typing a note. Not advised.

Also: make the note field a big tap target, because autofocus does not raise the keyboard. Test `window.close()` after save, to return to the source app.

### 4.3 How to suggest

| Source | Cost | Offline | Quality |
|---|---|---|---|
| Recent tags (last 5–8) | Very low | Yes, cached | Good for bursts on one topic |
| Frequent tags (top counts) | Very low | Yes, cached | Good, stable |
| Same domain history (tags used before on this host) | Low | Yes, cached | High for repeat sites |
| Title words that match existing tags | Low | Yes | Medium |
| Domain rules you write (Wallabag style) | Low | Yes | High, but needs upkeep |
| LLM in the pipeline, existing tags only | Medium | No | High if constrained, noisy if free |

**Lean:** recent + frequent + same-domain chips at capture, from a cached tag list. Add LLM suggestions later as a pipeline step. Limit it to existing tags or a short candidate list (Karakeep lesson). Show the results as one-tap suggestions in the list, not as applied tags. Mark suggested and own tags differently (Raindrop lesson).

### 4.4 Normalization rules [proposal]

- Trim, lowercase, Unicode NFC, strip a leading `#`, spaces to `-`.
- Max about 40 characters per tag and about 10 tags per item.
- Deduplicate per item.
- Do not stem plurals automatically ("news" breaks). Instead, autocomplete by prefix and warn on a near match ("did you mean `ai`?").
- Rename and merge in a tag manager. A merge rewrites all items.

### 4.5 Edit later

- Open the same note page for a server item. Edit note, tags and archived state.
- Queue edits offline like captures (D11), last write wins by `updatedAt`.
- Bulk tag in the list is useful later (Golder's "arduous" re-tagging), but not needed in round one.

### 4.6 Search and manage in the list

- Tag chips on each item. A tap filters by that tag.
- An "untagged" filter acts as the inbox.
- Text search over title, URL, note and summary (server side).
- Archive hides an item from the default view. Keep it separate from `status`, because `status` belongs to the pipeline.
- Delete with confirm. Hard delete, or soft delete first: open choice.

### 4.7 Desktop capture

- **A. Bookmarklet** that opens Squirrel's capture page with `url` and `title`. Effort: one small page path. Works in every browser. Avoids page CSP. **Lean: A first**, to prove the flow.
- **B. Desktop PWA share target.** No new code, if Windows shows the PWA. Several clicks per share. Verify with Edge and Chrome first.
- **C. Minimal Chrome extension** (unpacked, single user) with Alt+S and a popup with tag chips. Best daily flow. More effort. Cookie auth from an extension context needs a test [unverified].
- **D. OS hotkey tool** (AutoHotkey and similar). Fragile, no tags. Not advised.

## 5. Implications for the data model and contract [proposal]

- `CaptureItem`: add `tags: string[]` (normalized, default empty), `archivedAt: string|null`, `updatedAt`.
- Later: `suggestedTags: [{tag, source}]` from the pipeline, and `meta: {siteName, description, imageUrl}` from the fetch step.
- `POST /api/captures`: add optional `tags`. The contract says a change needs a new `schemaVersion`, so use `2` and keep accepting `1`.
- New 400 codes: `invalid-tag`, `too-many-tags`.
- `GET /api/tags` returns `[{tag, count, lastUsedAt}]`. The PWA caches it in IndexedDB for offline chips.
- Optional: `GET /api/tags?host=example.com` for same-domain suggestions. The client can also compute this from a cached tag-per-host map.
- `PATCH /api/captures/{id}` with `{note?, tags?, archived?}`. Returns 200 with the item, or 404. Idempotent.
- `DELETE /api/captures/{id}`: 204, or 404.
- `GET /api/captures`: add `tag`, `untagged=true`, `q` and `archived` (default `false`).
- `POST /api/tags/rename` with `{from, to}`: merges when `to` exists.
- Store: PostgreSQL `text[]` with a GIN index, or a join table. Cosmos: an array with `ARRAY_CONTAINS`. The shared adapter test suite must define tag, search and archive behavior first (repo rule).
- Migration: an additive column with a default. This is safe for expand/contract.
- Client: a `pending-update` IndexedDB state for offline edits, synced like captures.
