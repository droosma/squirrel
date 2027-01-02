# The text of a Reddit post: options

Status: options note, parked. Nothing is built. The owner decides when it is picked up ("document the option for now", 2027-01-02).
Date: 2027-01-02. Scope: docs only.

Labels: **[repo]** = checked in this repo. **[secondary]** = read in a source that is not Reddit itself. **[not tested]** = not verified.

Earlier notes: [extractor-port.md](extractor-port.md) (Reddit as the first extractor) and [rendered-page-capture.md](rendered-page-capture.md) (the extension sends the page).

## 1. What happens today

- A Reddit link gets no summary. The server gets an empty page of 8 KB with the title "Reddit", so the item ends `needs-extractor`. The `.json` and `.rss` addresses give 403 and 404. Measured on 2026-11-29 and in `extractor-port.md` 1.2. [repo]
- The extension sends only the title, the description and the address of the page. `extension/lib/capture.js`. [repo]
- `reddit` gives no learnings (limit 0 in `docs/pipeline-contract.md`), because there is no text. [repo]
- The browser fallback (`Browser:Enabled`, x64 only) tries a page again after `needs-extractor`. Nobody has tried it with a real Reddit post. [not tested]

## 2. Options

### A. The user gives the text (recommended)

The user has the post open already, so the text comes from there and not from a fetch.

- **On a computer:** when the user saves a Reddit post with the extension, it sends the post and the comments that are on the screen: title, subreddit, author, date, body, and for each comment the author, the score and the text. Only after the click of the user, as today (`activeTab`), and only what the page shows.
- **On a phone:** an item that ends `needs-extractor` has the button **Add the text** on its page. The user pastes the text. This works for each site that refuses the server, such as a news site with a login.
- **After that** the item is processed from `summarise` on: summary, learnings, things, search, the reading version.

What it needs:

- Contract first. A route that takes the text of an item, for example `PUT /api/captures/{id}/page-text` with `{ "title", "text", "blocks" }`, with its own size limit and the owner check. The result is stored as the artifacts `text`, `title` and `reading`, with a mark that the user gave it.
- A rule for **Process again**: a text that the user gave stays, and the server does not fetch over it, unless the user asks for that.
- `reddit` gets a limit for learnings above 0, also for links with a text only.
- The text is untrusted input, as each page (D46). Comments are written by strangers: the prompts treat them as data.
- Names of people in comments are stored and go to Claude. A setting to leave out the comments.
- The Azure host refuses the route (D47).

Setup: none on the server. The user updates the extension once.

For: no request of the server to Reddit, no account, no key, and it works for other sites too. Against: on a phone it takes a copy and a paste, and a long thread has only the comments that were loaded.

### B. The official API of Reddit

OAuth with an app of the user and a key in the settings.

- Since November 2025 each app needs the approval of Reddit, small personal ones too, and personal requests are refused at times. Public access to the API is said to end in March 2027. [secondary: [redditapis.com](https://www.redditapis.com/blogs/reddit-data-api-2026), [activepieces.com](https://www.activepieces.com/blog/reddit-api-access-in-2026-how-to-get-started); these companies sell or use other ways in, and their dates differ. The text of Reddit itself was not read.]
- Each user of Squirrel needs an app and an approval of his own.

Not recommended unless Reddit itself says otherwise. Read its policy first.

### C. A browser that passes the bot check

A skill on the computer of the owner (`read-reddit`) reads one post with headless Chrome and a profile that holds the cookies of earlier visits.

- It works around the bot detection of Reddit on purpose. Its own text says that this is likely against the terms of Reddit, and asks for one address at a time, never in a loop.
- In Squirrel it would run by itself for each saved link, for everybody who installs it. D41 chose not to do that for sites that refuse it.
- It can stop at any time with a captcha.

**Not for the product.** By hand it fits with option A: somebody reads one post with the skill on request, and sends the text through the route of A.

## 3. When it is picked up

1. The route, the artifacts and the rule for **Process again** (contract, store, API).
2. **Add the text** on the page of a link.
3. The extension reads a Reddit post.
4. The limit for learnings of `reddit`, and a sample thread in `tests/extraction/cases/` made by hand, without text of real people.

Questions for the owner then: are comments stored by default, and how many at most? Does the extension offer this for other sites too, or only the button on the page of a link?
