# Capture contract v45

This is the contract between capture clients (the PWA and the browser extension) and the Capture port.
Both sides build against this file.
Change it only with a new `schemaVersion`.
It holds only what a client sees.
Queue messages, pipeline steps, handlers and artifacts are internal: see `docs/pipeline-contract.md`.

Targets: the self-hosted host implements every endpoint.
Azure is a capture-only target (DESIGN.md D47): it stores and queues captures, and runs no pipeline, so items there stay in `captured`.

## What is new in v45

v45 gives the links of one entity in one topic, so that a tap on a tool or a book shows its links in a topic of any size ([#1288](https://github.com/droosma/squirrel/issues/1288)): the new route `GET /api/topics/{id}/entities/{entityId}/items`.
It is additive: no other route changes, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only: the Azure host has no such route, so it answers 404 (D47).

### GET /api/topics/{id}/entities/{entityId}/items (v45)

The items of the topic that name the entity, the one that joined the topic last first, in parts.

| Parameter | Meaning |
|---|---|
| `limit` | The most items in one part: a whole number from 1. Without it: 20. A value above 200 counts as 200. |
| `continuationToken` | The value of `continuationToken` of the part before. |

An empty value counts as absent.
A `limit` that is not a whole number from 1 gives 400 `invalid-limit`.
A `continuationToken` that the server did not give gives 400 `invalid-continuation-token`.

The answer is `{ "items": [{ "id", "title", "url", "capturedAt" }], "itemCount", "continuationToken" }`.
`items` are as in `GET /api/topics/{id}`.
`itemCount` is the number of all items of the topic that name the entity, and `continuationToken` is null in the last part.
An `entityId` of a merged entity answers for the entity that it was merged into.
An entity of the caller that no item of the topic names gives an empty list.
A topic or an entity that the caller does not have gives 404 `not-found`.
401 and 403 as for the topic route.
The answer holds only items of the topic and of the caller.
An item that joins the topic between two parts is in no later part, so the parts of one read give each item once.

A client asks only for what it does not have: when it has each id of `itemIds` and `itemCount` is not higher than their number, it asks nothing.
On a server without the route (404) a client shows the links that it has.

## What is new in v44

v44 gives a topic in parts, so that the page of a large topic stays usable on a phone ([#1268](https://github.com/droosma/squirrel/issues/1268)): the parameters `limit` and `continuationToken` of `GET /api/topics/{id}`, the new route `GET /api/topics/{id}/entities` and new parameters of the MCP tool `get_topic`.
It is additive on the HTTP routes: a request without `limit` is answered as in v43, and the `schemaVersion` of capture bodies stays 2.
Only `get_topic` answers in parts also without `limit`.
Self-hosted host only (D47).

### GET /api/topics/{id} in parts (v44)

| Parameter | Meaning |
|---|---|
| `limit` | The most items in one part: a whole number from 1. A value above 200 counts as 200. |
| `continuationToken` | The value of `continuationToken` of the part before. Only together with `limit`. |

An empty value counts as absent.
A `limit` that is not a whole number from 1, and a `continuationToken` without `limit`, give 400 `invalid-limit`.
A `continuationToken` that the server did not give gives 400 `invalid-continuation-token`.

With `limit` the answer has the fields of the answer without `limit`, with these changes:

| Field | Meaning |
|---|---|
| `items` | At most `limit` items, the one that joined the topic last first. |
| `itemCount` | The number of all items of the topic. |
| `continuationToken` | The token for the next part, with older items, or null when there is none. |
| `entities` | When the first part holds all items, all entities, in the order of the answer without `limit`. Else for each type at most 20 entities: a type with more has the 20 that the most items of the topic name, most first, and a type with at most 20 has all of them, in the order of the answer without `limit`. |
| `entities.<type>[].itemIds` | When the first part holds all items, all ids. Else at most 20 ids. With more than 50 entities in the answer, each one has at most the whole part of 1,000 divided by that number (at least 1), so that the answer stays small. |
| `entities.<type>[].itemCount` | The number of items of the topic that name the entity. |
| `entityCounts` | For each type of `entities` the number of all entities of the topic of that type. |

The first part holds all items when its `continuationToken` is null.
When an entity has more ids than it gets, it gets the ones that joined the topic last, last first.
Else its ids are as in the answer without `limit`.
A part with a `continuationToken` in the request has empty `entities` and `entityCounts`.
An item that joins the topic between two parts is in no later part: a read from the first part shows it.
So the parts of one read give each item once.
A server of an earlier release ignores both parameters and answers without `itemCount`, `continuationToken` and `entityCounts`: a client then has the whole topic.

### GET /api/topics/{id}/entities (v44)

All entities of one type of the topic, in parts, in the order of their names (lower case, by code point), then by id.
A client that shows the 20 of `entities` already skips their ids.

| Parameter | Meaning |
|---|---|
| `type` | Required: `book`, `skill`, `project`, `person`, `organisation` or `concept`. Else 400 `invalid-type`. |
| `limit` | As above. Without it: 50. |
| `continuationToken` | The value of `continuationToken` of the part before. |

The answer is `{ "entities": [{ "id", "name", "url", "status", "itemIds", "itemCount" }], "entityCount", "continuationToken" }`.
`entityCount` is the number of all entities of the type, and `continuationToken` is null in the last part.
`itemIds` are at most 20, and fewer with more than 50 entities in the part, as above for a topic with more parts.
A new entity between two parts moves no other one, so no entity comes twice.
An entity that is renamed or merged between two parts can be missed or come twice: a read from the first part is right again.
401, 403, 404, `invalid-limit` and `invalid-continuation-token` as for the topic route.

## What is new in v43

v43 gives the topics of an item with the item, so that the page of a link shows them without a read of any topic ([#1267](https://github.com/droosma/squirrel/issues/1267)): the field `topics` of `GET /api/captures/{id}`.
It is additive: no field or route of v42 goes away, and the `schemaVersion` of capture bodies stays 2.
A client of an earlier release ignores it.

### `topics` (v43)

`GET /api/captures/{id}` has `topics`: one `{ "id", "name" }` for each topic of the caller that holds the item, in every state, in the order of `GET /api/topics`.
It is `[]` when there is none.
A topic of another user is never in it.
An archived item has its topics too.
The list items (`GET /api/captures` and `PATCH`) do not have the field.
A client that does not find the field (an older server) shows no topics, and does not read the topics in its place.
In the MCP tool `get_item`, `topics[].name` is wrapped in the untrusted-content envelope with `source="model-generated"`.
The Azure host has no topics, so the list is `[]` there (D47).

## What is new in v42

v42 gives a client the stored text of a saved article, so that it can show it to read ([#1154](https://github.com/droosma/squirrel/issues/1154)): the new route `GET /api/captures/{id}/text` and the field `hasText` of the item and of a queue entry.
It is additive: no field or route of v41 goes away, and the `schemaVersion` of capture bodies stays 2.
A client of an earlier release ignores them.
Self-hosted host only: the Azure host has no such route, so it answers 404, and `hasText` is `false` there (D47).

### GET /api/captures/{id}/text (v42)

The reading version of the item: the article as a list of blocks, without what does not belong to it.
The answer is the reading version exactly as it is stored.
The route never gives the raw page text.
How the worker makes it: `docs/pipeline-contract.md`, "Reading version".

```json
{ "version": 1, "title": "…", "language": "en", "words": 812,
  "blocks": [ { "kind": "heading", "level": 2, "text": "…" }, { "kind": "paragraph", "text": "…" } ] }
```

| Field | Meaning |
|---|---|
| `version` | The number of the shape, now `1`. |
| `title`, `language` | The title and the language of the page, each a string or null. |
| `words` | The number of words that a reader reads. |
| `rough` | There, and `true`, only for a rough version: its blocks are the lines of the page text. A client treats an absent field as `false`. |
| `blocks[].kind` | `heading`, `paragraph`, `item`, `quote`, `code`, `table` or `caption`. A client shows an unknown kind as a paragraph. |
| `blocks[].level` | Only on a `heading`. |
| `blocks[].text` | Plain text from a web page. A client renders it as text, never as HTML. A `code` and a `table` block can hold line breaks. |

The answer has `Cache-Control: private` and an `ETag` that changes only when the stored version changes.
A request with that value in `If-None-Match` gets 304 with no body and the same two headers.
A weak form of the value (`W/`) counts as the same value.

| Status | When | Body |
|---|---|---|
| 200 | The item has a text | the shape above |
| 304 | The item has a text, and `If-None-Match` names its `ETag` | none |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |
| 404 | No item of the caller with this id: unknown id or another user's item | `{ "error": "not-found", "message": "<text>" }` |
| 404 | The item has no text | `{ "error": "no-text", "message": "<text>" }` |

An item has a text when its `sourceType` is `web` and a reading version is stored for it.
The `status` does not matter: a run that is not finished, or that gave no new text, leaves the text of an earlier run.
A run that gets the page text but cannot make its reading version removes the earlier one, and then the item has no text.
An item that was saved before the reading version gets one from the worker, and has no text until then.

### `hasText` (v42)

`GET /api/captures/{id}` and each entry of `GET /api/queue` have `hasText`: `true` when the item has a text, as "GET /api/captures/{id}/text" says, else `false`.
So a client offers the reader without a second request.
The value can be old when the client uses it: a client treats a 404 of the text route as "no reader".
The list items (`GET /api/captures` and `PATCH`) do not have the field.

## What is new in v41

v41 shows that the item of a `yes` on a guess is not there yet: each entry of `things` has the fields `pending` and `waits` ("`things` (v32)"), and the server makes the item also when the first try fails ([#1196](https://github.com/droosma/squirrel/issues/1196)).
It is additive: no field or route of v40 goes away, and the `schemaVersion` of capture bodies stays 2.
A client of an earlier release ignores them.
Self-hosted host only (D47).

## What is new in v40

v40 shows the steps of an update ([#1171](https://github.com/droosma/squirrel/issues/1171)): the update shape of `GET /api/update` and of the 202 answer of `POST /api/update` has the fields `step`, `stepAt`, `startedAt`, `progress`, `size`, `steps` and `news` ("The update shape").
It is additive: no field or route of v39 goes away, and the `schemaVersion` of capture bodies stays 2.
A client of an earlier release ignores them.
Self-hosted host only (D47).

## What is new in v39

v39 adds a short form of the list for the overview: `GET /api/captures?view=overview`, and the finds of one post with `GET /api/captures?via=<id>` ("The overview (v39)").
It is additive: without `view` and `via`, the list and its items are as before, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only: the Azure host ignores `via` and `view=overview` and answers with the list as before (D47).

### The overview (v39)

`GET /api/captures` takes two more query parameters.

| Parameter | Values | Meaning |
|---|---|---|
| `view` | `overview` | The answer holds overview entries. Empty counts as absent. Another value is 400 `invalid-filter`. |
| `via` | an item id | Only the finds of this post, as overview entries, also without `view`. Empty counts as absent. An id that is no post of the caller gives an empty list. |

The other parameters, the checks, the errors and the access rule are those of the list.

```json
{
  "items": [
    {
      "id": "7b0c2f9e-4d1a-4c55-9a3e-1f2d3c4b5a69",
      "url": "https://www.instagram.com/reel/abc/",
      "sourceType": "instagram",
      "capturedAt": "2026-12-20T10:00:00.000Z",
      "title": "Books to read",
      "summary": "Six books on how to think. Each has one idea.",
      "state": null,
      "minutes": 3,
      "newLearnings": 1,
      "queued": true,
      "made": { "count": 6, "kind": "book", "names": ["Book 1", "Book 2", "Book 3", "Book 4", "Book 5"] },
      "via": null
    }
  ],
  "continuationToken": null
}
```

| Field | Type | Notes |
|---|---|---|
| `id`, `url`, `sourceType`, `capturedAt` | as in `CaptureItem` | |
| `title` | string or null | `displayTitle`, else `title`. |
| `summary` | string or null | As in `CaptureItem`. A wide screen shows its first sentence in the row. |
| `state` | string or null | `null` when all is well (`summarised`, `processed`). `working`: `captured`, `processing`. `blocked`: `blocked-auth`, `blocked-quota`. `failed`: `failed`, `needs-extractor`. |
| `minutes` | int or null | The time to read, listen or watch: the estimate of the caller's reading queue entry, unread or done, rounded to minutes, at least 1. `null` when there is no entry or no estimate yet; a find has no entry until the user queues it. |
| `newLearnings` | int | The learnings of the item with no earlier item (`isNew`) that are not ticked off. |
| `queued` | boolean | The item is in the caller's reading queue and not done. |
| `made` | object or null | The finds that stand with this post. `count` is their number. `kind` is `tool`, `book` or `article` when all are of that kind, else `mixed`; a find with no thing kind is a `tool` at `github`, an `article` at `web`, and `mixed` elsewhere. `names` holds at most 5 of them in the order of the post: the name of the thing, else the title, else the URL. |
| `via` | object or null | `{ "id", "title" }` of the post that names this item: the oldest post that is not archived, else the oldest post. The oldest post is the one with the first `capturedAt`. |

`title`, `summary`, `made.names` and `via.title` are model output or text of web pages: render them as text, never as HTML.

**Posts and finds.**
A post names its finds: the items at the other end of its `mentions` connections (`related`).
A find can be an item that the worker made (`client` `squirrel/found`) or an item that the user saved.

In a list with no `via`, no `q` and no filter (`status`, `sourceType`, `tag`, `untagged`, and `archived` absent or `false`):

- A find that the worker made is not an entry when a post that names it is in the list.
  It is counted in `made` of one post only: the oldest of those posts that is not archived.
- Such a post is one that the user saved, or a find with no post that is not archived and that the user did not also save.
  So a find of a find is an entry of its own, with `via`.
- A find that the user saved is an entry, with `via`.
  It is in no `made`.
- A find that the worker made and that the user also saved (the same repository, video or page), before or after, is one entry: the saved item, with `via`.
  The made item is in no `made`; search and `via` give it.
  This is so also when its post is archived or deleted.
  A saved item that is archived does not count here.
- The finds of an archived or deleted post are entries again, unless another post holds them or the user also saved them.

With `q`, a filter or `via`, each match is an entry of its own, with its `via`, and `made` is `null`.

`via=<id>` gives all finds of the post, those that the user saved too, so it can give more than `made.count`.
Like the list it leaves out archived finds unless `archived` says otherwise.

**The order of a post.**
The finds of a post are in the order in which the post got its `mentions` connections: the order of the post.
`made.names` and `via=<id>` use this order, also when all finds have one `capturedAt`.
`status`, `sourceType`, `q`, `tag`, `untagged` and `archived` take finds out and do not change the order.
A connection keeps its place when the post runs again; a new one comes last.

**Order and paging.**
Without `via`, as in the list: by `capturedAt` of the entries, newest first.
With `via`, the order of the post; the `continuationToken` holds the last find of the page and its place in that order, so the next page starts after that find.
When that find is gone (deleted), the next page starts at its place.
A token of `via` from an earlier release holds no place: 400 `invalid-continuation-token`.
An item that is not an entry takes no place on a page, so a page with a `continuationToken` is not empty because of finds.
A `continuationToken` belongs to its list (the list, the overview, or the finds of one post) and its filters; else it is 400 `invalid-continuation-token`.
`GET /api/captures/counts` counts every item, as before.

## What is new in v38

v38 lets the user answer a guess of a thing: the route `POST /api/captures/{id}/things/answer` ("Answer a guess").
No field of a response changes, and the `schemaVersion` of capture bodies stays 2.
A client of an earlier release does not call the route.
Self-hosted host only: the Azure host has no such route (D47).

### Answer a guess (v38)

`POST /api/captures/{id}/things/answer`, with the request checks of the other routes of an item.

```json
{ "kind": "book", "name": "Project Hail Mary", "maker": "Andy Weir", "url": "https://www.goodreads.com/book/isbn/9780593135204", "answer": "yes" }
```

`kind`, `name`, `maker` and `url` are those of an entry of `things` with `status` `guess`.
`answer` is `yes` or `no`.

| Answer | What the item shows from then on |
|---|---|
| `yes` | The thing is `confirmed` at that address, also after a new run that is less sure or guesses another address; it then has no `details`. A new run that is `confirmed` at another address wins. The worker makes the item of the thing, as for each confirmed thing, without a call to Claude. The thing has `pending` `true` until `itemId` is there. When the worker cannot make the item, it tries again, also after it gave up; at the limit of items of a day it tries the next day |
| `no` | The thing is `none`, with the search address of its kind or no address. A new run that gives the same address does not bring it back. Another address is a new guess. An item that the thing had before the answer stays. `links` leaves out the address |

| Status | When |
|---|---|
| 200 | The answer is stored. The body is the item, as `GET /api/captures/{id}` gives it. The same answer again is 200 too: a client can repeat it after a failure |
| 400 `invalid-body` | A value is missing, or `answer` is not `yes` or `no` |
| 404 `not-found` | No item with this id of the caller |
| 409 `no-guess` | The latest result of the post has no guess with this thing and address |

`tools` (v17) does not change with an answer.
A client of this release reads `things`, which the server also builds from an old `tools` result.

## What is new in v37

v37 adds the fields `progress` and `folderUrl` to the OneDrive shape, so a client can show how far a run is that writes notes now ("The OneDrive shape").
It is additive: no field or route of v36 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).

## What is new in v36

v36 adds the field `effective` to `media.enabled` in `GET /api/settings`: whether media is on when the server value counts ("GET /api/settings").
It is additive: no field or route of v35 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).

## What is new in v35

v35 says when a session with Microsoft is fresh: only after a sign-in that asked Microsoft for a real sign-in ("A fresh sign-in").
No field, route or status changes, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).

## What is new in v34

v34 adds the field `wait` to `backfill` in `GET /api/settings`: why the older links wait for Claude ("GET /api/settings").
It is additive: no field or route of v33 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).

## What is new in v33

v33 lets the Settings page set up a login provider in three steps: the field `oneDriveClientId` of `GET /api/settings`, and the field `wrongFields` of `POST /api/settings/check` and `POST /setup/check`, which says whether the client id or the client secret is wrong.
It also adds the setting `media.screen` ("Setting names"): an admin can turn off that Squirrel reads what a video or photo post shows on the screen.
It is additive: no field or route of v32 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).

## What is new in v32

v32 shows the things that a post presents (DESIGN.md [D1072](decisions/D1072.md)): the fields `things` and `thing`, and `said` and `rating` in `related[]`.
It is additive: a response only gets new fields, no route or request body changes, and the `schemaVersion` of capture bodies stays 2.
A client that does not know the fields ignores them.
Self-hosted host only: the Azure host returns `null` for them (D47).
How the worker fills them: `docs/pipeline-contract.md`, "Things".

### `things` (v32)

In `CaptureItem` and `CaptureListItem`.
The things of a post, in the order of the post, at most 20, or `null` when there is none.
A client shows them in groups under their `label`, so it needs no list of kinds.

```json
{
  "things": [
    {
      "kind": "book",
      "label": "Books",
      "name": "Project Hail Mary",
      "maker": "Andy Weir",
      "said": "The one that got me back into reading",
      "rating": "10/10",
      "seen": ["screen"],
      "status": "confirmed",
      "url": "https://www.goodreads.com/book/isbn/9780593135204",
      "title": "Project Hail Mary",
      "details": { "author": "Andy Weir", "year": 2021, "isbn": "9780593135204" },
      "itemId": "7b0c2f9e-4d1a-4c55-9a3e-1f2d3c4b5a69"
    },
    {
      "kind": "tool",
      "label": "Tools",
      "name": "Sprite Stacking",
      "maker": null,
      "said": "Claude draws a tiny car and stacks it into 3D",
      "rating": null,
      "seen": ["caption", "screen"],
      "status": "none",
      "url": null,
      "title": null,
      "details": {},
      "itemId": null
    }
  ]
}
```

| Field | Type | Notes |
|---|---|---|
| `kind`, `label` | string | The name of the kind, and the words to show above its things. A thing of a kind that this release does not know is stored and not returned. |
| `name` | string | The name as the post writes it. |
| `maker` | string or null | The author, brand or owner that the post names, else, for a `confirmed` thing, the one that the server found at its address. |
| `said`, `rating` | string or null | What the maker of this post says about the thing, and the rating that he gives, as written. |
| `seen` | array of strings | Where the post names it: `caption`, `comments`, `speech`, `screen`. `[]` for a thing from an old `tools` result. A client ignores a value that it does not know. |
| `status` | string | `confirmed`: `url` is the address of the thing. `guess`: it can be; a client shows it as a guess, never as confirmed. `none`: no sure address. |
| `url` | string or null | An `https` URL. With `none` it is `null`, or an address that searches for the thing. |
| `title` | string or null | The title at `url`. |
| `details` | object | Strings and numbers about the thing, for example `author` and `year`. `{}` when there are none, and when `status` is `guess`. With `status` `none` it holds only what the post says, for example the `author` of a book that no catalogue has. A client shows the keys that it knows and ignores the others. |
| `itemId` | string or null | The item of this thing. `null` when it has none, also after the user deleted it. |
| `pending` | boolean | `true`: the user said yes to this thing and its item is still to be made. `false` when `itemId` is there, and when no item is to come, for example after the user deleted it or when the post has its most items. |
| `waits` | string or null | Why a `pending` item waits: `daily-limit` when the limit of items of this UTC day is used up, so the item comes on a later day. Else `null`. A client ignores a value that it does not know. |

`name`, `maker`, `said`, `rating`, `title` and the strings of `details` are model output or text of web pages: render them as text, never as HTML.
The server checks the stored data again: it drops an entry with a blank name or an unknown status, and a `confirmed` or `guess` entry without an `https` URL.

### `thing` (v32)

In `CaptureItem` only.
For an item of a thing: `{ "kind", "label", "name", "maker", "details" }`, from the oldest item that mentions it and has this thing.
`details` are those of the thing there.
`null` for every other item.

```json
{ "thing": { "kind": "book", "label": "Books", "name": "Project Hail Mary", "maker": "Andy Weir", "details": { "year": 2021 } } }
```

### `said` and `rating` in `related[]` (v32)

Each entry of `related` has `said` and `rating`: what the maker of the post says about the thing that the other item is, or about this item when the other item is the post.
So each of two reels about one book keeps its own words.
`null` when there are none.
The server reads them from the latest `things` result of the post.

### `tools` and `things` (v32)

`things` replaces `tools`.
In this release the server returns both: `tools` as in v17, and `things`.
A client uses `things` when it is not `null`, else `tools`.
A later version removes `tools`, not earlier than the next release (`docs/pipeline-contract.md`, "From `tools` to `things`").

### MCP (v32)

`get_item` returns `things`, `thing` and `related`; `search_items` returns `things`.
`name`, `maker`, `said` and `rating` are wrapped in the untrusted-content envelope with `source="model-generated"`; `title` and the strings of `details` with `source="fetched-web-page"`.

## What is new in v31

v31 adds the field `backfill` to `GET /api/settings`: how many older items still get a new version of a pipeline step ("GET /api/settings").
It is additive: no field or route of v30 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).

## What is new in v30

v30 lets the self-hosted host use a Microsoft app for personal accounts only: the setting `microsoft.accounts` ("Setting names", "Microsoft accounts"), the check outcome `wrong-accounts` of `POST /api/settings/check` and `POST /setup/check`, and the query parameter `signin` of the redirect after a sign-in that Microsoft refuses.
No field or route of v29 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).

## What is new in v29

v29 lets one user sign in with more than one account (DESIGN.md [D1030](decisions/D1030.md)): the routes under `/api/logins`, the parameter `add` of `GET /.auth/login/{provider}`, the field `clientPrincipal.login` of `GET /.auth/me`, the request status `removed` and the errors `login-removed` and `sign-in-again`.
A change of the logins needs a fresh sign-in (`?again=1`).
No field or route of v28 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).
See "Logins of a user (v29)".

## What is new in v28

v28 adds the connection to the OneDrive of a user, for the notes of `docs/vault-contract.md`: the routes under `/api/settings/onedrive`.
It is additive: no field, status or route of v27 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only: the Azure host maps none of these routes (D47).

These routes are for each user with access, not only for an admin, and each one reads and changes only the connection of the caller.
"Authentication and authorization" applies, with its request checks.
No route takes a body.
No answer holds a token.
Each answer has `Cache-Control: no-store`.

The configuration key `OneDrive:ClientId` names the app at Microsoft.
Without it, `GET /api/settings/onedrive` answers `not-available`, and the other routes answer 404 `not-found`.

### The OneDrive shape (v28)

```json
{ "state": "connected", "account": "name@example.com", "folder": "Apps/Squirrel",
  "notes": { "written": 318, "waiting": 0 }, "lastSyncedAt": "2026-12-27T14:05:00.000Z",
  "trouble": null, "signIn": null,
  "folderUrl": "https://onedrive.live.com/…",
  "progress": { "done": 120, "total": 318, "current": "Hyperion" } }
```

| Field | Meaning |
|---|---|
| `state` | `not-available` (no client id), `not-connected`, `signing-in` or `connected`. |
| `account` | The name of the Microsoft account, or `""` when Microsoft gives none. Null unless `connected`. |
| `folder` | The folder of Squirrel in that OneDrive, as Microsoft names it. Null when it is not known. |
| `notes` | `written`: the notes that Squirrel wrote and that it still keeps. `waiting`: the notes that the last run found to write and did not write yet. Null unless `connected`. |
| `lastSyncedAt` | When the last run ended with nothing left to write. Null before that. |
| `trouble` | Null, or `{ "code": "<code>", "message": "<words>" }`. Clients show `message` as text. |
| `folderUrl` | **(v37)** The address of the folder of Squirrel on the web, as Microsoft gives it. Only an `https` address. Null unless `connected`, and when it is not known. |
| `progress` | **(v37)** Not null only while a run writes notes. `total`: the notes to write. `done`: how many of them are written. `current`: the name of the note that the run writes now, or null; clients show it as text. A writing of more than one run (a run writes at most 200 notes) counts on. The value is at most about a second old. A run that stopped without an end leaves a value that is older than 1 minute, and the host then gives null. |
| `signIn` | Null unless `signing-in`: `{ "userCode": "ABCD-EFGH", "address": "https://…", "expiresAt": "…" }`. The user enters `userCode` at `address`. The device code itself is never returned. |

| `trouble.code` | `state` | Meaning | What helps |
|---|---|---|---|
| `signed-out` | `connected` | Microsoft ended the sign-in, or the stored token cannot be read | Connect again |
| `refused` | `connected` | Microsoft refuses the request | Connect again |
| `full` | `connected` | The OneDrive is full | Make room; Squirrel tries again |
| `busy` | `connected` | Microsoft asks to wait | Nothing; Squirrel tries again |
| `out-of-reach` | `connected` | Microsoft cannot be reached | Nothing; Squirrel tries again |
| `sign-in-refused` | `not-connected` or `connected` | The user refused at Microsoft | Connect again |
| `sign-in-expired` | `not-connected` or `connected` | The code ran out | Connect again |

The connection stores its own trouble (the first five codes).
The host keeps the result of a failed sign-in (`sign-in-refused`, `sign-in-expired`) apart from it, in memory, until the next sign-in starts, `DELETE` or a restart.
While the host keeps it, `trouble` shows it.
It changes nothing in the connection: a connection that `signed-out` or `refused` stopped stays stopped.

While `progress` is not null a client can ask again every 2 seconds.

### GET /api/settings/onedrive (v28)

200 with the OneDrive shape.
It makes no call to Microsoft.

### POST /api/settings/onedrive/connect (v28)

Starts a sign-in with a device code.
One sign-in runs at a time for each user: while one runs, the answer holds its code.
A connected user can sign in again; the present connection stays until the new sign-in is done.
The host keeps a sign-in in memory, so a restart ends it.

| Status | When | Body |
|---|---|---|
| 200 | A sign-in runs | the OneDrive shape with `state` `signing-in` |
| 502 | Microsoft cannot be reached or refuses to start | `onedrive-unreachable` |
| 503 | The server cannot store a sign-in: no usable settings key | `no-settings-key` |

### GET /api/settings/onedrive/connect (v28)

The page calls this while a sign-in runs.
The host asks Microsoft no more often than Microsoft allows; a call in between answers from memory.
200 with the OneDrive shape: `signing-in` while the user is not done, `connected` when the sign-in is done, else the state from before with `sign-in-refused` or `sign-in-expired`.
Without a sign-in it answers as `GET /api/settings/onedrive`.
When the sign-in is done, a run is queued.
When the server cannot store the finished sign-in, the sign-in ends and the answer is 503 `no-settings-key`.

Each Microsoft account of the user has its own list of written notes (vault contract, "Accounts").
A sign-in goes on with the list of its account.
An account that is new to the user starts with an empty list, so all notes are written to that OneDrive.
`notes` counts the list of the connected account.

### DELETE /api/settings/onedrive (v28)

Forgets the token, ends a sign-in and stops the runs.
It answers at once: an active run ends before its next upload or delete, so at most the one upload that is on its way still arrives.
The notes stay in the OneDrive, and Squirrel keeps their lists (vault contract, "Accounts").
204, also when there was no connection.

### POST /api/settings/onedrive/sync (v28)

"Write now": queues a run.

| Status | When | Body |
|---|---|---|
| 202 | A run is queued or waits already | the OneDrive shape |
| 409 | No connection | `not-connected` |
| 409 | The connection is stopped by `signed-out` or `refused`, also while `trouble` shows a failed sign-in | `sign-in-needed` |

## What is new in v27

v27 adds more kinds of information that Squirrel takes from a link: the field `extracts` of `GET /api/captures/{id}`.
It is additive: no field, status or route of v26 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only: the Azure host returns `null` (D47).
How the worker fills it: `docs/pipeline-contract.md`, "Extracts".

```json
{ "extracts": [ { "kind": "facts", "label": "Facts and numbers",
    "entries": [ { "text": "…", "detail": "…", "quote": null } ] } ] }
```

| Field | Meaning |
|---|---|
| `extracts` | One group for each kind that has entries for the item, in the order of the list of kinds. `[]` when there is none. A kind that this release does not know is stored and not returned. |
| `extracts[].kind`, `extracts[].label` | The name of the kind and the words to show above its entries. A client shows each group under its `label` and needs no list of kinds. |
| `extracts[].entries` | The entries in the order of the model: `text` (at most 300 characters), `detail` (at most 500, or null) and `quote` (words of the page, at most 200, or null). All three are model output about a web page: render them as text, never as HTML. |

The one kind of v27 is `facts`, "Facts and numbers": at most 8, for `web`, `arxiv`, `youtube` and `podcast`.
The list items (`GET /api/captures`) do not have the field.
In the MCP tool `get_item`, `entries[].text`, `entries[].detail` and `entries[].quote` are wrapped in the untrusted-content envelope with `source="model-generated"`.

## What is new in v26

The answer of `GET /api/learnings` has a new field `links`: from how many items the learnings come.
It is additive: no field, status or route of v25 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only (D47).

## What is new in v25

v25 says who a connected item is from, when it was saved and why it is the article of a post: the fields `creator`, `capturedAt` and `confirmedFacts` in `related[]`, and `creator` and `capturedAt` in `creator.items[]`.
It is additive: a response only gets new fields, no route or request body changes, and the `schemaVersion` of capture bodies stays 2.
A client that does not know the fields ignores them.
Self-hosted host only: the Azure host returns `null` for `related` and `creator` (D47).

## What is new in v24

Self-hosted host only.
The nginx address is a setting that setup and Settings change in the browser ([D945](decisions/D945.md)):

- A new setting `proxyAddress` ("Setting names", "The nginx address").
- `GET /api/settings` has a new field `proxyChange`.
- A new route `POST /api/settings/public-check`.
- `PUT /api/settings` and `PUT /setup/settings` can ask the server to change its firewall.
- The public check offers the address that the request came from.

## What is new in v23

v23 adds learnings (DESIGN.md [D928](decisions/D928.md)): each idea that a saved link teaches, with every link that says it.
It adds the routes under `/api/learnings`, fields on the item responses and the reprocess value `learnings`.
It is additive: no field, status or route of v22 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only: the Azure host maps no learnings route and returns `null` for the new item fields (D47).
How the worker fills them: `docs/pipeline-contract.md`, "Learnings".

A learning belongs to one user.
Each route shows and changes only the learnings of the caller.
The checks of "Authentication and authorization" apply: 401 and 403 first; then, for `PATCH` and `POST`, "Request checks" (403 `forbidden-origin`, 415, 413); then the body and the query (400); then the lookup (404), where an id of another user is the same as an unknown id; then 409.
Error bodies are `{ "error": "<code>", "message": "<text>" }`.
All text of a learning is model output about web pages: render it as text, never as HTML.

### The learning shape (v23)

```json
{ "id": "…", "text": "Turn hard rules into hooks", "why": "An instruction can be forgotten.",
  "how": "Add a deny rule or a CI check.", "links": 2, "sources": 1, "done": false,
  "createdAt": "2026-12-27T10:00:00.000Z" }
```

| Field | Meaning |
|---|---|
| `text` | The idea, at most 120 characters. A longer text of the model, also of `why` and `how`, ends after a whole word with `…`. |
| `why` | The reason, at most 200 characters. |
| `how` | How to do it, at most 300 characters, or null. |
| `links` | The number of items behind the learning. 0 for a learning that no link says any more: it was ticked when a new read of its links gave other learnings. It stays when the user unticks it. |
| `sources` | The number of real sources: an item that mentions another item of the same learning does not count. At least 1, or 0 when `links` is 0. |
| `done` | The user does this already. |

`text`, `why` and `how` are those of the leading link, the one with `original` `true`.

### GET /api/learnings (v23)

Query parameters, all optional.
An empty value counts as absent.

| Parameter | Values | Meaning |
|---|---|---|
| `sort` | `heard` (default), `newest` | `heard`: most `sources`, then most `links`, then newest. `newest`: by `createdAt`, newest first. Ties by id ascending. |
| `todo` | `true`, `false` (default) | `true`: without the learnings that are `done`. |
| `topicId` | a topic id | Only learnings with a source in that topic. An unknown topic, also one of another user, gives an empty list. |
| `continuationToken` | from an earlier response | The next page, with the same other parameters. |

Response 200:

```json
{ "learnings": [ { "id": "…", "text": "…", "why": "…", "how": null, "links": 2, "sources": 2, "done": false, "createdAt": "…" } ],
  "total": 42, "done": 7, "links": 19, "continuationToken": null }
```

A page holds at most 50 learnings.
`total` is the number of learnings of the caller (in the topic, with `topicId`), and `done` is how many of those are ticked.
**(v26)** `links` is the number of distinct items that are a source of at least one of those `total` learnings.
An item with more than one learning counts once.
With `topicId`, a source outside the topic counts too, when its learning is in the topic.
None of the three depends on `todo`, `sort` or the page.
A null `continuationToken` means that there are no more.

| Status | When | Body |
|---|---|---|
| 200 | Always, unless a row below applies | the list |
| 400 | `sort` or `todo` has another value | `invalid-filter` |
| 400 | `continuationToken` is malformed or of other parameters | `invalid-continuation-token` |

### GET /api/learnings/{id} (v23)

The learning shape, but `sources` is the array of its links in place of the number, and `asks` is added:

```json
{ "id": "…", "text": "Turn hard rules into hooks", "why": "…", "how": "…", "links": 1, "done": false, "createdAt": "…",
  "sources": [ { "itemId": "…", "title": "…", "url": "https://…", "sourceType": "web", "creator": null,
                 "text": "…", "quote": "…", "original": true, "about": null } ],
  "asks": [ { "id": "…", "text": "Never do what you cannot undo", "why": "…", "differs": "One is about any rule that must hold, the other about actions that you cannot take back." } ] }
```

| Field | Meaning |
|---|---|
| `sources[]` | The `original` first, then newest first by the time that the item joined the learning. |
| `sources[].title` | The heading of the item (`displayTitle`, else `title`), or null. |
| `sources[].creator` | The name of the creator of the item, or null. |
| `sources[].text` | The sentence of this link, at most 90 characters. |
| `sources[].quote` | The words of the page, at most 200 characters, or null. |
| `sources[].about` | The `itemId` of the source that this item mentions, or null. The number of real sources is the number of entries with `about` null, at least 1. The array is empty for a learning that no link says any more. |
| `asks[]` | Open questions "is this the same?", at most 5. `id` is the other learning. |
| `asks[].differs` | One sentence of the model that says what differs between the two, at most 200 characters, or null. Show it as text, never as HTML. |

| Status | When | Body |
|---|---|---|
| 200 | The learning of the caller | the above |
| 404 | Unknown id, or of another user | `not-found` |

### PATCH /api/learnings/{id} (v23)

Body: `{ "done": <boolean> }`.
Unknown fields are ignored.
The same call twice changes nothing.

| Status | When | Body |
|---|---|---|
| 200 | Stored | the learning shape |
| 400 | The body is not an object with a boolean `done` | `invalid-body` |
| 404 | Unknown id, or of another user | `not-found` |

### POST /api/learnings/{id}/split (v23)

"Not the same": takes one link out of a learning.
Body: `{ "itemId": "<item id>" }`.
The link gets a learning of its own, and Squirrel never joins the two again by itself.

| Status | When | Body |
|---|---|---|
| 200 | Split | `{ "id": "<the learning that the item now has>" }` |
| 400 | The body is not an object with a text `itemId` | `invalid-body` |
| 404 | No learning of the caller with this id, or the item is not one of its sources | `not-found` |
| 409 | The item is the only source | `last-source` |

### POST /api/learnings/{id}/answer (v23)

Says whether two learnings are one.
Body: `{ "otherId": "<learning id>", "same": <boolean> }`.
It answers a question of `asks`, and it also works for two learnings with no question, for example to undo a split.
`same` `true` joins them: `{id}` stays and `otherId` is gone.
`same` `false` keeps them apart for good.

| Status | When | Body |
|---|---|---|
| 200 | Stored | `{ "id": "<{id}>" }` |
| 400 | Not an object with a text `otherId` and a boolean `same`, or `otherId` equals `{id}` | `invalid-body` |
| 404 | `{id}` or `otherId` is unknown or of another user | `not-found` |

### Item fields (v23)

`GET /api/captures/{id}` adds:

```json
{ "learnings": [ { "id": "…", "text": "…", "why": "…", "how": null, "links": 2, "isNew": false, "done": false } ],
  "knownLearnings": 1,
  "creator": { "name": "…", "items": [ { "id": "…", "title": "…", "url": "https://…", "sourceType": "instagram",
      "creator": "…", "capturedAt": "2026-12-27T10:00:00.000Z" } ] } }
```

| Field | Meaning |
|---|---|
| `learnings` | The learnings of the item, the new ones first, then in the order of the item. At most 12 for `web`, `arxiv`, `youtube` and `podcast`, 5 for `instagram`. `[]` when there is nothing to learn, and for every other source type. `null` when the worker has not read the item for learnings. A read that ended with an error does not count: the item keeps the learnings of an earlier read, and with none the value is `null`. |
| `learnings[].isNew` | No link that joined the learning before the link of this item, other than one that mentions this item or that it mentions, says it. The order is that in which the links joined, not that in which the user saved them: the worker reads older items newest first, so an older item can get `false` because of a link that the user saved later. |
| `knownLearnings` | The number of `learnings` with `isNew` `false`, or null when `learnings` is null. |
| `creator` | Who made the item, with at most 10 other items of the caller by the same creator, newest first by `capturedAt`. **(v25)** Each of these items has `capturedAt` and `creator` (the same name as `creator.name`). `null` when there is none. |

`CaptureListItem` (`GET /api/captures` and `PATCH`) adds `learningCount` (the number of `learnings`) and `knownLearnings`.
Both are null when `learnings` is null.

## What is new in v22

v22 gives a finding of research a reason (DESIGN.md [D911](decisions/D911.md)): the field `why` of `findings[]`, and at most 20 findings of the model in place of 12.
It is additive: no field, status or route of v21 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only, like v18 (D47).

## What is new in v21

v21 adds export and import through the app (DESIGN.md [D882](decisions/D882.md)): the routes under `/api/export` for an admin, and under `/setup/import` for setup, of the self-hosted host.
It is additive: no field, status or route of v20 goes away, and the `schemaVersion` of capture bodies stays 2.
Azure has no such routes (D47).

The password of an export never goes into an answer or a log.
A password is one line: at most 1024 characters and no control character.

### POST /api/export (v21)

Body: `{ "password": "<text>" }`, at least 12 characters.
It starts a new export and deletes an older one.

| Status | When | Body |
|---|---|---|
| 202 | The export starts | `{ "id": "<text>", "state": "running" }` |
| 400 | The body is not a JSON object with a text `password` | `{ "error": "invalid-body", "message": "<text>" }` |
| 400 | The password is not allowed | `{ "error": "invalid-password", "message": "<text>" }` |
| 409 | An export already runs or waits | `{ "error": "export-running", "message": "<text>" }` |
| 503 | The server cannot make an export from the app | `{ "error": "not-supported", "message": "<text>" }` |

The server checks the caller first: 401, then 403 without a body (no access, or not an admin).
Then the write checks of "Request checks" apply.
This order holds for all `/api/export` routes.

### GET /api/export (v21)

| Status | When | Body |
|---|---|---|
| 200 | There is an export that runs, is ready or failed | `{ "id": "<text>", "state": "running", "size": null, "message": null }` |
| 404 | There is none: never made, downloaded or older than 1 hour | `{ "error": "no-export", "message": "<text>" }` |

`state` is `running`, `ready` or `failed`.
`size` is the number of bytes of a `ready` export, else null.
`message` is one line that says why a `failed` export failed, else null.
The answer has `Cache-Control: no-store`.

### GET /api/export/file (v21)

| Status | When | Body |
|---|---|---|
| 200 | The export is `ready` | the file, `application/octet-stream`, `Content-Disposition: attachment` with a name that ends in `.squirrel` |
| 403 | `Sec-Fetch-Site` is `cross-site` | `{ "error": "forbidden-origin", "message": "<text>" }` |
| 404 | There is no `ready` export | `{ "error": "no-export", "message": "<text>" }` |

The server deletes the file after a full download.
A download that breaks keeps it.
A download of an older export does not delete a new one.
The answer has `X-Accel-Buffering: no`, so nginx does not take the file before the browser does.
The server also deletes it 1 hour after it was made.
The route answers no `Range`.

### PUT /setup/import/file (v21)

Body: the export file, `Content-Type: application/octet-stream`.
It replaces an earlier upload.
The routes under `/setup/import` follow "Who can reach the routes", with a setup session, and answer 404 on a server with an active admin.

| Status | When | Body |
|---|---|---|
| 204 | The file is stored | none |
| 400 | The body is empty | `{ "error": "empty-file", "message": "<text>" }` |
| 409 | An import runs, at the start or at the end of the upload | `{ "error": "import-running", "message": "<text>" }` |
| 413 | The file is larger than the free disk space of the server, or than 4 GB | `{ "error": "body-too-large", "message": "<text>" }` |
| 503 | The server cannot import from the browser | `{ "error": "not-supported", "message": "<text>" }` |

403 `forbidden-origin` and 415 are those of "Request checks", with `application/octet-stream` as the content type.
The limit of 1 MiB does not apply.
The server keeps no part of an upload that stops or is too large.
It deletes an upload that nobody imports after 24 hours.

### POST /setup/import (v21)

Body: `{ "password": "<text>" }`.
It puts the uploaded export in place.
It never replaces the items or the admin of a server: the import then fails.

| Status | When | Body |
|---|---|---|
| 202 | The import starts | `{ "state": "running" }`, and the import cookie |
| 400 | The body is not a JSON object with a text `password` | `{ "error": "invalid-body", "message": "<text>" }` |
| 400 | The password is empty or not one line | `{ "error": "invalid-password", "message": "<text>" }` |
| 409 | No file is uploaded | `{ "error": "no-file", "message": "<text>" }` |
| 409 | An import runs | `{ "error": "import-running", "message": "<text>" }` |
| 503 | The server cannot import from the browser | `{ "error": "not-supported", "message": "<text>" }` |

A failed import changes nothing and keeps the file, so a client can `POST` again without a new upload.

### GET /setup/import (v21)

| Status | When | Body |
|---|---|---|
| 200 | An import was started | `{ "state": "done", "items": 2, "users": 1, "message": null }` |
| 404 | None was started | `{ "error": "no-import", "message": "<text>" }` |

`state` is `running`, `done` or `failed`.
`items` and `users` are numbers only with `done`, else null.
`message` says why a `failed` import failed, else null.

The server stops during the import, so a `GET` can fail for a short time: a client tries again.
A good import ends setup and brings its own login keys, so the setup session stops working.
This route therefore also accepts the import cookie (`squirrel.import`, `HttpOnly`, `SameSite=Strict`, path `/setup/import`, 24 hours), from the local network, also after setup ended.
After the server answered `done` and has an admin, it closes the setup port.

## What is new in v20

v20 adds an update from the app (DESIGN.md [D878](decisions/D878.md)): the routes `GET /api/update` and `POST /api/update` for an admin of the self-hosted host.
It is additive: no field, status or route of v19 goes away, and the `schemaVersion` of capture bodies stays 2.
Azure has no such routes (D47).

The server checks the caller first: 401, then 403 without a body (no access, or not an admin).
Then the write checks of "Request checks" apply to `POST` (403 `forbidden-origin`).
`POST` takes no request body.
Each 200 answer to `GET` has `Cache-Control: no-store`.

### The update shape (v20)

```json
{ "current": "0.23.0", "latest": "0.24.0", "available": true,
  "notesUrl": "https://github.com/droosma/squirrel/releases/tag/v0.24.0",
  "state": "idle", "from": null, "to": null, "message": null,
  "step": null, "stepAt": null, "startedAt": null, "progress": null, "size": null,
  "steps": null, "news": ["Squirrel now shows each step of an update."] }
```

| Field | Meaning |
|---|---|
| `current` | The release of the web host that answers, or null when the server is not installed from a release. |
| `latest` | The newest release, or null when the server does not know it: GitHub did not give a release named `v<MAJOR>.<MINOR>.<PATCH>`, also when it refused the request (403, 429), or the server cannot update from the app. |
| `available` | True only when `latest` is a higher `MAJOR.MINOR.PATCH` than `current`. It is false when one of the two is not such a version. It does not depend on `state`. |
| `notesUrl` | The release page of `latest`, or null when `latest` is null. |
| `state` | `idle` (no update is known), `running`, `done` or `failed`. `done` and `failed` stay until the next update. An update from the terminal of the server shows here too. |
| `from`, `to` | The release before the update and the one that it installs. Both are null when `state` is `idle`. Each can be null when it is not known. |
| `message` | With `failed`: one line that says why, else null. When GitHub did not give the release, it says so: no answer, a release without a file for this processor, or too many requests from this address, with the minutes to wait when GitHub says them. It holds no secret. |
| `step` | **(v40)** The step that runs, or with `done` and `failed` the last one (the table below). A client shows an unknown value as "Working on it". Null when it is not known: `idle`, an update that waits for its start, or an update script from before v40. |
| `stepAt` | **(v40)** When that step started (UTC, `YYYY-MM-DDTHH:MM:SSZ`), or null. |
| `startedAt` | **(v40)** When the update started, in the same format, or null. |
| `progress` | **(v40)** 0 to 1: how much of the download is there. Null when the step is not `download`, when the state is not `running` or when the size is not known. |
| `size` | **(v40)** The size of the download in bytes, set together with `progress`, else null. |
| `steps` | **(v40)** Each step that started, in order, as `{ "step": "…", "at": "…" }`. The last one is `step` and `stepAt`, except when the old release is not healthy either (below the table of steps). A step ends where the next one starts. Null when `step` is null. |
| `news` | **(v40)** What is new in `current`, not in `latest`, from the section `## [<current>]` of `CHANGELOG.md` in the folder of the installed release: its opening text, one entry for each sentence, at most 3 (below the table). A client renders each entry as text. Null when there is none, or when the server cannot update from the app. |

The text of `news` **(v40)**:

- The opening text is the first paragraph of the section before its first `###` heading; a list item is not an opening text.
- A sentence ends at `.`, `!` or `?` when white space and then a capital letter or a digit follow, with quotes or brackets around them allowed.
- A version number such as `0.30.0` does not end a sentence, and `e.g.`, `i.e.`, `vs.` and `approx.` do not either.
- A section without an opening text gives the first entry of `### Added` and then the first entry of `### Fixed`, each only its first sentence.
- A sentence is never cut, also when it is longer than 160 characters.
- Each entry is plain text without list marks, links, marks for bold and code, and issue numbers in brackets.
- `deploy/release-prepare.sh` refuses an opening text of more than 3 sentences or 300 characters.

The steps of an update **(v40)**, in this order:

| `step` | What runs |
|---|---|
| `download` | The download of the release. Not there for an update from a file. |
| `verify` | The checksum and the build provenance. |
| `quiet` | The wait until no job runs, at most 500 seconds. |
| `backup` | The backup. |
| `install` | The files, the tools and the runtime. |
| `database` | The database. |
| `restart` | The restart of the services. The server can be away. |
| `check` | The health check. |
| `back` | Only when the health check failed: the way back to the old release. A `failed` update with `step` `back` failed its health check, and the old release runs again. |

**(v40)** When the old release is not healthy either, the update ends `failed` with `step` `check`: `steps` has `back` before its end, and `stepAt` is the start of `check`.
A client does not say that the old release runs well: it says that it is not healthy either.

The server asks GitHub only for a `GET` or a `POST` of this route, and at most once an hour, also after a failure.
It does not use the GitHub API: it sends `HEAD https://github.com/<repo>/releases/latest`, does not follow the redirect, and reads the version from the `location` header, which ends in `/releases/tag/v<version>`.
The update on the server gets the release the same way.
There is no background request.
The web host restarts during an update, so a `GET` can fail for a short time: a client tries again.
**(v40)** While `step` is known, a client asks each second.

### GET /api/update (v20)

| Status | When | Body |
|---|---|---|
| 200 | Always, for an admin. Also when GitHub does not answer (`latest` null). | the update shape |

### POST /api/update (v20)

It asks the server to install the newest release.
The client chooses no version and no source.

| Status | When | Body |
|---|---|---|
| 202 | The request is made | the update shape with `state` `running` |
| 409 | An update already runs or waits | `{ "error": "update-running", "message": "<text>" }` |
| 409 | `available` is false: no newer release is known | `{ "error": "already-current", "message": "<text>" }` |
| 503 | The server cannot update from the app (no such server) | `{ "error": "not-supported", "message": "<text>" }` |

The rows are checked in this order: `not-supported`, `update-running`, `already-current`.

## What is new in v19

v19 adds new sources for research (DESIGN.md [D824](decisions/D824.md)): for research that allows it, the server searches Hacker News, GitHub and arXiv, and the user keeps or skips what it found.
It adds the field `web` to two request bodies, three fields to the research answers and three routes.
It is additive: no field or status of v18 goes away, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only, like v18 (D47).
How the worker searches: `docs/pipeline-contract.md`, "New sources".

The rules of "What is new in v18" for owner, 401, 403, 415, 413 and 404 apply to each route here and are not repeated in the tables.
`POST .../look`, `.../keep` and `.../skip` take no request body.

### The research shape (v19)

The shape of v18 has `web`, `nextLookAt` and `suggestions` too, and each open question has `state`:

```json
{ "web": true, "nextLookAt": "…",
  "suggestions": [{ "id": "…", "title": "…", "url": "…", "place": "github", "reason": "…", "foundAt": "…" }],
  "questions": [{ "id": "…", "text": "What does it cost per month?", "origin": "model", "state": "open" }] }
```

| Field | Meaning |
|---|---|
| `web` | The switch "look for new sources on the web". `false` for research from before v19: nobody agreed to it yet. |
| `nextLookAt` | From when the next weekly look can run, in the format of `capturedAt`. It can be in the past: the look then runs at the next check of the worker. Null when `web` is `false` or the research is stopped. |
| `suggestions` | Only the suggestions that wait for a decision, oldest first by `foundAt`, ties by id. A kept or skipped one is not in the list. A suggestion is not a source: no answer, finding or chat reads it. |
| `suggestions[].title`, `.url` | From the search result: untrusted data. Render the title as text. `url` is an `http` or `https` address. The title has at most 200 characters. |
| `suggestions[].place` | `hackernews`, `github` or `arxiv`. Clients show an unknown value as text. |
| `suggestions[].reason` | Why it could help, at most 200 characters. Model output: render it as text. |
| `questions[].state` | `open`, or `looking` while a look for this question waits or runs. |

### POST /api/research: `web` (v19)

Request body: `{ "question": "<text>", "topicId": "<optional>", "web": <optional boolean> }`.
Without `web` the value is `true`.
This also applies when the request opens a stopped research again.
With `web` `true` the first weekly look can run at once.

| Status | When | Body |
|---|---|---|
| 202 | As v18 | the research |
| 400 | As v18, or `web` is not a boolean | `{ "error": "invalid-body", "message": "<text>" }` |

The other rows of "POST /api/research (v18)" stay.

### PATCH /api/research/{id}: `web` (v19)

Request body: `{ "question": "<text>", "stopped": <boolean>, "web": <boolean> }`, all optional.
A field that is absent does not change.
`web` queues no run.

- `web: true` on a research with `web` `false` lets the next weekly look run at once.
  On a stopped research the looks start when the research starts again.
- `web: false` ends the looks: no new search request is made, and each `looking` question becomes `open`.
  The waiting suggestions stay.
- `stopped: true` also makes each `looking` question `open`.

| Status | When | Body |
|---|---|---|
| 200 | The change is stored | the research |
| 400 | As v18, or `web` is not a boolean | `{ "error": "invalid-body", "message": "<text>" }` |

The other rows of "PATCH /api/research/{id} (v18)" stay.

### POST /api/research/{id}/questions/{qid}/look (v19)

It looks for new sources for one open question, at once and not only in the weekly look.
The question has the state `looking` until the look ends.
It then has the state `open` again, also when the look found nothing or failed.
What it found is in `suggestions`.
A later run can remove the question.
A call for a question that is already `looking` changes nothing and does not count for the daily limit.

| Status | When | Body |
|---|---|---|
| 202 | The look is queued, or one already waits or runs | the open question, `state` `looking` |
| 404 | No research of the caller with this id, or no open question `{qid}` in it | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The research is stopped | `{ "error": "research-stopped", "message": "<text>" }` |
| 409 | `web` is `false` | `{ "error": "web-off", "message": "<text>" }` |
| 429 | The research got 5 suggestions in the last 7 days | `{ "error": "week-full", "message": "<text>", "lookAgainAt": "…" }` |
| 429 | The caller used "Look" 10 times on this day (UTC) | `{ "error": "too-many-looks", "message": "<text>" }` |

The rows are checked in this order: 404, `research-stopped`, `web-off`, already `looking`, `week-full`, `too-many-looks`.
A `week-full` refusal queues nothing and does not count for the daily limit.
`lookAgainAt` is the time from which the research has room again, in the format of `capturedAt`: 7 days after the oldest of the 5 newest suggestions.
A look that is queued while the research has room, and that runs when it has none, ends without a search.
When the job cannot be queued, the server sets the question back to `open` and answers 500.
That call counts for the daily limit.

### POST /api/research/{id}/suggestions/{sid}/keep (v19)

It saves the suggestion as an item of the caller (`client` `research/1`, no note), and links it to the topic of the research.
The item does not enter the reading queue.
When the caller already has an item with that address, that item is linked and no item is made.
The item is then a source, and a run renews the answer: for a new item after the pipeline has read it.
It works also with `web` `false` and on a stopped research, which is not renewed.

| Status | When | Body |
|---|---|---|
| 200 | The item is saved. A second call returns the same `itemId`, also when the item was deleted after the first call | `{ "itemId": "…" }` |
| 404 | No research of the caller with this id, or no suggestion `{sid}` in it | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The suggestion is skipped | `{ "error": "already-decided", "message": "<text>" }` |

When the pipeline job of the new item cannot be queued, the answer is still 200: the item is stored with status `captured`, and the sweep of the worker queues it later.

### POST /api/research/{id}/suggestions/{sid}/skip (v19)

It removes the suggestion for good: the same address is never suggested again for this research.

| Status | When | Body |
|---|---|---|
| 204 | The suggestion is skipped, also on a second call | none |
| 404 | No research of the caller with this id, or no suggestion `{sid}` in it | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The suggestion is kept | `{ "error": "already-decided", "message": "<text>" }` |

### Live message `research` (v19)

The message of v18 is also sent when the suggestions of a research change or the `state` of an open question changes.
Its shape does not change: the client reads the research with `GET /api/research/{id}`.

### Limits (v19)

| Limit | Value |
|---|---|
| New suggestions of one research | at most 5 in any 7 days; kept and skipped ones count |
| "Look" of one user | at most 10 on one day (UTC) |
| Searches of one look | at most 3, each sent to the three places |
| Title of a suggestion, reason of a suggestion | at most 200 characters each |

## What is new in v18

v18 adds research (DESIGN.md D809): a question on a topic that gets a written answer with its sources, renewed when the topic grows, and a chat about it.
It adds seven routes, the fields `researchId` and `stoppedResearchId` on the topic routes and two live messages.
It is additive: no existing request body changes, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only: the Functions host maps no research route and there is no Cosmos adapter for the research store (D47).
How the worker fills it: `docs/pipeline-contract.md`, "Research".

Every route here is for the caller only.
A research or message of another user answers the same 404 as an unknown id.
Every route can answer 401 (not logged in, no redirect) and 403 (not on the allow-list; no body).
On `POST` and `PATCH`, "Request checks" apply (403 `forbidden-origin`, 415, 413).
These rows are not repeated in the tables below.

A **running** research is one with `stopped` `false`, whatever its `status`.

### The research shape (v18)

v19 adds fields to this shape: "The research shape (v19)".

```json
{ "id": "…", "topicId": "…", "name": "AI at home", "question": "Can I run a useful AI model at home?",
  "status": "ready", "stopped": false, "answer": "Yes, for small daily jobs [1].", "citations": ["itemA"],
  "findings": [{ "id": "…", "text": "… [1]", "citations": ["itemA"], "kind": "one-source", "origin": "model", "why": "…" }],
  "questions": [{ "id": "…", "text": "What does it cost per month?", "origin": "model" }],
  "sources": [{ "id": "itemA", "title": "…", "url": "…", "sourceType": "web", "capturedAt": "…", "summary": "…" }],
  "updatedAt": "…", "error": null }
```

| Field | Meaning |
|---|---|
| `id` | The research id, set by the server. |
| `topicId`, `name` | The topic of the research and its name. |
| `question` | The question as stored (see "POST /api/research"). |
| `status` | `pending`, `running`, `ready`, `waiting-quota` or `failed`. Clients show an unknown value as text. |
| `stopped` | `true`: the answer is not renewed. The research stays readable. |
| `answer` | At most 1500 characters of plain text, or null: no run finished yet, or no source holds an answer. It is model output: render it as text, never as HTML. While a new run is busy, and after a failed run, the last answer stays. |
| `citations` | The ids of the items that `answer` cites, in marker order. A marker `[n]` cites `citations[n - 1]`. `[]` when `answer` is null. |
| `findings` | The findings: those of the model in the order of the model, then the kept chat answers, oldest first. |
| `findings[].text`, `.citations` | Plain text with its own markers: `[n]` cites the `citations` of this finding. A finding has at least one citation. |
| `findings[].why` | **(v22)** The reason for the finding, at most 300 characters of plain text without markers, or null: a finding from the chat, or from before v22, has none. Model output: render it as text. |
| `findings[].kind` | `agree` (two or more sources), `one-source` or `disagree` (the sources say different things). |
| `findings[].origin` | `model` (from a run) or `chat` (kept from the chat). A run replaces only the `model` findings. |
| `questions` | The open questions, oldest first. `origin` is `model` or `user`. |
| `sources` | The items of the topic, newest first by `capturedAt`, at most 30, then each other item that `answer` or a finding cites. `title` is the heading of the item (`displayTitle`, else `title`, else `url`). `summary` is null when the item has none. |
| `updatedAt` | When the last run finished, in the format of `capturedAt`, or null. |
| `error` | Why the last run failed, at most 200 characters, else null. Set only with `failed`. Render it as text. |

A cited id can be missing from `sources`: a message can cite an item that is not among them, and a deleted item is never in it.
A client reads such an id with `GET /api/captures/{id}`.
A 404 means that the item is deleted: the client shows the marker without a link.
The id of a deleted item can stay in `citations` until a run replaces the text, and in a chat message or chat finding for good.

A status goes `pending` -> `running` -> `ready` or `failed`.
A usage limit moves `running` to `waiting-quota`, and the server moves it back to `running` when it tries again.
A new run moves `ready` or `failed` to `pending`.

### POST /api/research (v18)

Request body: `{ "question": "<text>", "topicId": "<optional>" }`.
The server removes every NUL character (U+0000), then trims white space at both ends of `question`.
The result has 1 to 500 characters.
Unknown fields are ignored.

- Without `topicId` (or with null) the server creates an `active` topic of kind `topic`.
  Its name is the question without its final question marks, cut at a word to at most 60 characters.
  When nothing is left, the name is the question, cut the same way.
  When the caller has a topic with that name, a space and the first free number from 2 follow.
- With `topicId` the topic of the caller becomes `active`.
- When the topic has a stopped research, the server opens that research again with the new question.
  It keeps its `id`, answer, findings, open questions and messages.

The server then stores the research as `pending` and queues a run.

| Status | When | Body |
|---|---|---|
| 202 | The research is stored and the run is queued | the research, `status` `pending` |
| 400 | The body is not a JSON object, `question` is missing or not a string, or `topicId` is not a string or null | `{ "error": "invalid-body", "message": "<text>" }` |
| 400 | `question` is empty or longer than 500 characters | `{ "error": "invalid-question", "message": "<text>" }` |
| 404 | `topicId` is not a topic of the caller | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The topic has a running research | `{ "error": "research-exists", "message": "<text>" }` |
| 409 | The caller has 10 running research topics | `{ "error": "too-many-research", "message": "<text>" }` |

A request that is refused creates and changes no topic.
When the job cannot be queued, the server sets the research to `failed` and answers 500.

### GET /api/research/{id} (v18)

| Status | When | Body |
|---|---|---|
| 200 | The research is the caller's, stopped or not | the research |
| 404 | No research of the caller with this id | `{ "error": "not-found", "message": "<text>" }` |

### PATCH /api/research/{id} (v18)

Request body: `{ "question": "<text>", "stopped": <boolean> }`, both optional.
The rules of `question` are those of "POST /api/research".
A field that is absent does not change.

- A new `question` queues a run, except when the research is stopped after this request.
  A question equal to the stored one is not new.
- `stopped: true` ends the renewals.
  A `pending`, `running` or `waiting-quota` research becomes `ready` and keeps its last answer.
- `stopped: false` on a stopped research starts the renewals again and queues a run.

| Status | When | Body |
|---|---|---|
| 200 | The change is stored | the research |
| 400 | The body is not a JSON object, `question` is not a string, or `stopped` is not a boolean | `{ "error": "invalid-body", "message": "<text>" }` |
| 400 | `question` is empty or longer than 500 characters | `{ "error": "invalid-question", "message": "<text>" }` |
| 404 | No research of the caller with this id | `{ "error": "not-found", "message": "<text>" }` |
| 409 | `stopped: false` on a stopped research while the caller has 10 running research topics. Nothing changes | `{ "error": "too-many-research", "message": "<text>" }` |

When the job cannot be queued, the rule of "POST /api/research" applies.

### POST /api/research/{id}/questions (v18)

Request body: `{ "text": "<text>" }`, with the rules of `question` in "POST /api/research".
It adds an open question with `origin` `user`.
It queues no run: the next run reads it, and removes it when the sources answer it.

| Status | When | Body |
|---|---|---|
| 201 | The question is stored | `{ "id": "…", "text": "…", "origin": "user" }`, since v19 with `"state": "open"` |
| 400 | The body is not a JSON object, or `text` is missing or not a string | `{ "error": "invalid-body", "message": "<text>" }` |
| 400 | `text` is empty or longer than 500 characters | `{ "error": "invalid-question", "message": "<text>" }` |
| 404 | No research of the caller with this id | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The research has 20 open questions with `origin` `user` | `{ "error": "too-many-questions", "message": "<text>" }` |

### The message shape (v18)

One message is one turn of the chat: a question and its answer.

```json
{ "id": "…", "question": "Is it cheaper than a subscription?", "status": "answered",
  "answer": "Your sources disagree… [1] … [2]", "citations": ["itemA", "itemB"], "answered": true,
  "keptFindingId": null, "createdAt": "…", "error": null }
```

| Field | Meaning |
|---|---|
| `status` | The statuses of an ask: `pending`, `answering`, `answered`, `waiting-quota` or `failed` ("The ask shape (v11)"). `answered` and `failed` are final. |
| `answer` | At most 1500 characters of plain text, or null until `status` is `answered`. Model output: render it as text. |
| `citations` | The ids of the cited items, in marker order. |
| `answered` | Null until `status` is `answered`. `false`: the sources of the topic do not hold the answer. An answer with no citation always has `false`. |
| `keptFindingId` | The id of the finding that "keep" made, else null. |
| `error` | Why the turn failed, at most 200 characters, else null. |

### GET /api/research/{id}/messages (v18)

| Status | When | Body |
|---|---|---|
| 200 | The research is the caller's, stopped or not | `{ "messages": [ <message>, … ] }`, the newest 200 messages, oldest first |
| 404 | No research of the caller with this id | `{ "error": "not-found", "message": "<text>" }` |

### POST /api/research/{id}/messages (v18)

Request body: `{ "question": "<text>" }`, with the rules of `question` in "POST /api/research".
A new message is accepted while an earlier one is not finished.
The order of the answers is not guaranteed: a turn that waits for quota or a retry can be answered after a later one, and the later one is then answered without it.

| Status | When | Body |
|---|---|---|
| 202 | The message is stored and queued | the message, `status` `pending` |
| 400 | The body is not a JSON object, or `question` is missing or not a string | `{ "error": "invalid-body", "message": "<text>" }` |
| 400 | `question` is empty or longer than 500 characters | `{ "error": "invalid-question", "message": "<text>" }` |
| 404 | No research of the caller with this id | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The research is stopped | `{ "error": "research-stopped", "message": "<text>" }` |

When the job cannot be queued, the server sets the message to `failed` and answers 500.

### POST /api/research/{id}/messages/{mid}/keep (v18)

No request body.
It makes a finding from the answer of a message: `text` and `citations` are those of the answer, `origin` is `chat`, and `kind` is that of the answer: `disagree` when its sources say different things (two or more citations), else `agree` with two or more citations, else `one-source`.
It works also on a stopped research.
It is the only way in which the chat changes the research page.

| Status | When | Body |
|---|---|---|
| 200 | The finding is stored. A second call returns the same finding | the finding, the shape of `findings[]` |
| 404 | No research of the caller with this id, or no message `{mid}` in it | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The message is not `answered`, or its `answered` is `false` | `{ "error": "nothing-to-keep", "message": "<text>" }` |

### `researchId` and `stoppedResearchId` on the topic routes (v18)

Each entry of `GET /api/topics` and the response of `GET /api/topics/{id}` have `researchId`: the id of the running research of the topic, else null (also when the research is stopped).
They also have `stoppedResearchId`: the id of the stopped research of the topic, else null.
At most one of the two fields is set.
A client uses `stoppedResearchId` to show a stopped research, which stays readable.
The MCP tools `list_topics` and `get_topic` return both fields too, outside the untrusted-content envelope.

### Live messages `research` and `research-message` (v18)

`GET /api/live` also sends these (see "Live updates").
Only the sockets of the owner get them.

```json
{ "type": "research", "id": "…", "status": "ready" }
{ "type": "research-message", "researchId": "…", "id": "…", "status": "answered" }
```

The first is sent when the status of a research changes, and the client reads it with `GET /api/research/{id}`.
The second is sent when the status of a message changes, and the client reads `GET /api/research/{researchId}/messages`.

### Limits (v18)

| Limit | Value |
|---|---|
| A research question, a chat question, an open question | 1 to 500 characters |
| Running research topics of one user | 10 |
| Answer of a research, answer of a chat turn | at most 1500 characters |
| Text of a finding of the model | at most 500 characters |
| Reason (`why`) of a finding **(v22)** | at most 300 characters |
| Findings of the model in a research | at most 20 **(v22)** |
| Open questions of the model in a research | at most 6 |
| Open questions of the user in a research | at most 20 |
| Messages in one response | the newest 200 |
| Items of the topic in `sources` | the newest 30, plus the other cited items |

## What is new in v17

v17 shows what a post presents and what belongs together (DESIGN.md D133 to D138): the fields `tools`, `foundVia` and `related`, items that the worker makes itself ("found items"), and automatic tags for some items.
It is additive: a response only gets new fields, no route or request body changes, and the `schemaVersion` of capture bodies stays 2.
A client that does not know the fields ignores them.
Self-hosted host only: the Azure host returns `null` for the three fields (D47).
How the worker fills them: `docs/pipeline-contract.md`, steps `things` (which writes the `repos` result) and `found`.

### `tools` (v17)

The tools, repositories, plugins or skills that the item itself presents, each with its repository when the worker found one.
In `CaptureItem` and `CaptureListItem`.
An array of at most 8 entries, in the order of the text, or `null` when there is none.

```json
"tools": [
  { "name": "Google Workspace CLI", "status": "confirmed", "url": "https://github.com/googleworkspace/cli", "title": "googleworkspace/cli" },
  { "name": "Some Tool", "status": "none", "url": null, "title": null }
]
```

| Field | Type | Notes |
|---|---|---|
| `name` | string | The name as the post gives it. |
| `status` | string | `confirmed`: this is the repository of the tool. `guess`: it can be the repository; a client shows it as a guess, never as confirmed. `none`: no repository found. |
| `url` | string or null | An `https://github.com/...` URL. `null` for `none`. |
| `title` | string or null | `owner/repo`. `null` for `none`. |

The server reads the field from the latest `repos` step result of the item and checks it again: an entry with an unknown status, or a `confirmed` or `guess` entry whose `url` is not an `https` URL on `github.com`, is dropped, and at most 8 entries are returned.

### `foundVia` (v17)

`{ "id", "title" }` or `null`.
In `CaptureItem` and `CaptureListItem`.
Set only for a found item (an item that the worker made, `client` `squirrel/found`): it names the oldest item that mentions it.
`null` for every other item, also for an item that the user saved and that another item mentions, and `null` when no item that mentions it exists any more.

### `related` (v17)

In `CaptureItem` only.
The items that this item mentions or that mention it: `[{ "id", "title", "url", "sourceType", "relation", "creator", "capturedAt", "confirmedFacts" }]`, at most 20, oldest connection first, or `null` when there is none.
`relation` is `mentions` (this item mentions the other) or `mentioned-by` (the other mentions this item).
`url`, `sourceType` and `capturedAt` are those of the other item.

**(v25)** `creator` is the name of the creator of the other item (a string, see "Item fields (v23)"), or `null`.
`confirmedFacts` says why Squirrel took the other item from this one: the number of facts from the post that were found in that page, from `details.facts` of the thing of this item at that address, and for an item of an earlier release from its `articles` step result (`docs/pipeline-contract.md`, "Things").
It is set only on a `mentions` entry whose `url` is the address of a `confirmed` thing or article with at least one fact (the same address as in "Found items": host without `www.`, path without a final `/`, no fragment and no `utm_*` parameter).
Else it is `null`.
The field belongs to no kind: each thing with `details.facts` gives it.
The finder of kind `article` is the only one that gives `facts` now.

In `foundVia` and `related`, `title` is the heading of the other item: its `displayTitle`, else its `title`, else `null`.
Both fields show only items of the caller.
A deleted item is in neither.

### Found items (v17)

The worker can make items from a shared post: the videos, repositories and articles that it presents.
A found item is a normal item of the same owner.
It is in the list, has its own summary and tags, and every item route works on it.
Its `client` is `squirrel/found` and it has no `note`.
It never enters the reading queue by itself; `POST /api/captures/{id}/queue` still adds it.
When the user deletes a found item, a new run of the item it was found via does not make it again.

### Automatic tags (v17)

Before v17 the worker applies no tag: a suggested tag is added only by a tap.
v17 has two exceptions: an item with `tools` (from v32: with `things`) and a found item get tags without a tap, once.
They are normal `tags`: the user can remove them, and a removed tag is not added again.
`updatedAt` does not change.
Every other item keeps its suggestions as chips.
Which tags: `docs/pipeline-contract.md`, "Automatic tags".

### MCP (v17)

`get_item` returns `tools`, `foundVia` and `related`; `search_items` returns `tools` and `foundVia`.
`tools[].name` (`source="model-generated"`), `tools[].title`, `foundVia.title` and `related[].title` and **(v25)** `related[].creator` and `creator.items[].creator` (`source="fetched-web-page"`) are wrapped in the untrusted-content envelope; the `item` of a value is the id of the item that holds it (`tools`) or that it names (`foundVia`, `related`, `creator.items`).
The other new values stay outside.

## What is new in v16

v16 adds the setup in the browser for a new self-hosted server (DESIGN.md D124 to D128): the routes under `/setup`, a `setup` parameter on `GET /.auth/login/{provider}`, and 503 `setup-not-finished` on `/api/*` for the local network while a server has no admin yet.
A server with an admin that does not open setup again sees no change, and the `schemaVersion` of capture bodies stays 2.
See "Setup (self-hosted host only)".

## What is new in v15

v15 adds stored settings (DESIGN.md D118 to D122): the routes `GET /api/settings`, `PUT /api/settings` and `POST /api/settings/check` for an admin of the self-hosted host.
It is additive: no existing route or request body changes, and the `schemaVersion` of capture bodies stays 2.
See "Settings (v15)".

## What is new in v14

v14 adds users with roles (DESIGN.md D113 to D116): a user table, the routes `/api/users` and `/api/access-request`, and the role `admin` in `/.auth/me`.
On the self-hosted host the allow-list now only fills an empty user table; on Azure it stays the access rule.
No existing route or request body changes, and the `schemaVersion` of capture bodies stays 2.
See "Users and access (v14)".

In this file, "not on the allow-list" and "leaves the allow-list" mean, on the self-hosted host from v14, "has no access" and "loses access" (see "Who has access").

## What is new in v13

v13 completes the reading queue.
`GET /api/queue` and the MCP tool `list_queue` get the field `unreadCount`, and an item that enters the queue after it settled gets a time estimate at once.
It is additive: no route or request body changes, and the `schemaVersion` of capture bodies stays 2.

## What is new in v12

v12 adds highlight marks to recall excerpts: each entry of `items` in `GET /api/recall`, in the MCP tool `recall` and in the `evidence` of an ask gets the field `highlights` (see "Highlight marks (v12)").
It is additive: `excerpt` stays plain text, no route or request body changes, and the `schemaVersion` of capture bodies stays 2.

## What is new in v11

v11 adds asks (DESIGN.md D108 to D111): a question about the caller's own collection that gets a short written answer with citations, kept per user.
It adds four routes, the live message `ask` and the MCP tools `list_asks` and `get_ask`.
It is additive: no existing route, request body or response changes, and the `schemaVersion` of capture bodies stays 2.
A client that does not know the live message `ask` ignores it.
Self-hosted host only: the Functions host maps no ask route and there is no Cosmos adapter for the ask store (D47).

### The ask shape (v11)

Every ask route and both MCP tools use this one shape.

```json
{ "id": "…", "question": "What do I know about event sourcing?", "status": "answered",
  "answer": "You saved three items… [1] … [2]", "citations": ["itemA", "itemB"],
  "evidence": { "items": [], "claims": [], "entities": [], "topics": [] },
  "createdAt": "…", "answeredAt": "…", "error": null }
```

| Field | Meaning |
|---|---|
| `id` | The ask id, set by the server. |
| `question` | The question as stored (see "POST /api/asks"). |
| `status` | `pending`, `answering`, `answered`, `waiting-quota` or `failed` (below). Clients show an unknown value as text. |
| `answer` | The answer, at most 1500 characters of plain text, or null until `status` is `answered`. It is model output: render it as text, never as HTML. A marker `[n]` cites `citations[n - 1]`. |
| `citations` | The ids of the cited items, in marker order. `[]` until answered, and `[]` for an answer that cites nothing. |
| `evidence` | The recall result that the answer was written from: the groups `items`, `claims`, `entities` and `topics` with the shapes of "GET /api/recall" (no `query`). Null until answered. It is a snapshot: it does not change when items change. |
| `createdAt`, `answeredAt` | Timestamps in the format of `capturedAt`. `answeredAt` is null until answered. |
| `error` | Why the ask failed, at most 200 characters, else null. Set only with `failed`. It can quote a tool's output: render it as text. |

Statuses: `pending` -> `answering` -> `answered` or `failed`.
A usage limit moves `answering` to `waiting-quota`, and the server moves it back to `answering` when it tries again.
`answered` and `failed` are final: "rerun" makes a new ask.

Deleting an item does not change kept asks.
Their `answer` and `evidence` keep their text, and a cited id then answers 404 on `GET /api/captures/{id}`.
There is no route that deletes an ask.

### POST /api/asks (v11)

Request body: `{ "question": "<text>" }`.
The server removes every NUL character (U+0000), then trims white space at both ends.
The result has 1 to 500 characters.
The server stores a `pending` ask for the caller and queues its job.
Unknown fields are ignored.
The write checks of "Request checks" apply.

| Status | When | Body |
|---|---|---|
| 202 | The ask is stored and queued | the ask, `status` `pending` |
| 400 | The body is not a JSON object, or `question` is missing or not a string | `{ "error": "invalid-body", "message": "<text>" }` |
| 400 | `question` is empty or longer than 500 characters | `{ "error": "invalid-question", "message": "<text>" }` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list; or the request is from another site | none; or `forbidden-origin` |

When the job cannot be queued, the server sets the ask to `failed` and answers 500.

### GET /api/asks (v11)

The caller's asks, newest first by `createdAt`, ties by `id` ascending (ordinal).
Query parameters, both optional: `pageSize` (default 20, a value above 50 is capped at 50, however large) and `continuationToken` (opaque, from an earlier response).
An empty value counts as absent.

Response 200: `{ "items": [ <ask>, ... ], "continuationToken": null }`.
Each entry is the full ask shape.
A null `continuationToken` means there are no more asks.

| Status | When | Body |
|---|---|---|
| 200 | Always, unless a row below applies | the list above |
| 400 | `pageSize` is not a positive whole number (digits only, at least 1) | `{ "error": "invalid-page-size", "message": "<text>" }` |
| 400 | `continuationToken` is malformed | `{ "error": "invalid-continuation-token", "message": "<text>" }` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |

### GET /api/asks/{id} (v11)

| Status | When | Body |
|---|---|---|
| 200 | The ask is the caller's | the ask |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |
| 404 | No ask of the caller with this id (also another user's ask) | `{ "error": "not-found", "message": "<text>" }` |

### POST /api/asks/{id}/rerun (v11)

Asks the same question again on the collection as it is now.
No request body.
The server makes a **new** ask with the same `question` and queues it; the old ask does not change.
It works in every `status`.
The write checks of "Request checks" apply.

| Status | When | Body |
|---|---|---|
| 202 | The new ask is stored and queued | the new ask, `status` `pending` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list; or the request is from another site | none; or `forbidden-origin` |
| 404 | No ask of the caller with this id | `{ "error": "not-found", "message": "<text>" }` |

When the job cannot be queued, the rule of "POST /api/asks" applies.

### Live message `ask` (v11)

`GET /api/live` also sends `{ "type": "ask", "id": "…", "status": "…" }` when the status of an ask changes (see "Live updates").
Only the sockets of the user who asked get it.
The client reads the ask with `GET /api/asks/{id}`.

### MCP tools `list_asks` and `get_ask` (v11)

The tools (Tools table, marked **(v11)**) read the kept asks of the token's caller.
`list_asks` takes `continuationToken` and returns the shape of `GET /api/asks`; `get_ask` takes `id` and returns the ask.
An error of the route comes back as an MCP tool error with its `message`.
`question`, `answer`, `error` and every title, excerpt, claim text and entity or topic name in `evidence` are wrapped in the untrusted-content envelope.
Ids, `status`, `citations`, the timestamps and the other evidence fields stay outside.
No tool starts or reruns an ask: MCP gives evidence (`recall`) and kept answers, and the calling agent writes its own answer (D111).

## What is new in v10

v10 adds the reading queue (DESIGN.md D104 to D107): each user's list of new items that wait until the user marks them done.
It adds the optional `queue` field to `POST /api/captures`, three routes and the MCP tool `list_queue`, and `archived: true` in a PATCH now also marks the item done.
It is additive: an old client keeps working, its captures enter the queue, no response of an existing route changes, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only: the Functions host maps no queue route and ignores `queue`, and there is no Cosmos adapter for the queue store (D47).

### Queue membership (v10)

The queue is per user: an entry belongs to one `(provider, userId)` and one item, and is unread or done.

- A new capture enters the caller's queue unless its body has `"queue": false` (see "POST /api/captures").
- **(v17)** A found item is not a capture of a client: it never enters the queue by itself (see "Found items").
- Items stored before v10 are not queued, unless a client retries their capture (see "POST /api/captures").
  `POST /api/captures/{id}/queue` adds any of the caller's items.
- Done (`POST /api/captures/{id}/done`) takes the item out of the queue.
- Archive takes it out too: a `PATCH` with `"archived": true` marks the caller's entry done, also when the item was already archived.
  `"archived": false` does not put it back.
- `DELETE /api/captures/{id}` removes the entry with the item.

**The settled rule:** `GET /api/queue` lists an unread entry only when its item is settled, that is, its `status` is not `captured` and not `processing`.
An item with a problem status (`needs-extractor`, `failed`, `blocked-auth`, `blocked-quota`) is settled, so it is listed.
A reprocess hides the item while it runs; the entry stays.

Item responses carry no queue state.
A client can offer "Queue this" on any item, because the add route is idempotent.

### GET /api/queue (v10)

The caller's unread, settled entries.
Query parameters, all optional:

| Parameter | Values | Meaning |
|---|---|---|
| `sort` | `newest` (default) or `oldest` | By `queuedAt`. Ties sort by `id` ascending (ordinal). |
| `topic` | a topic id of `GET /api/topics` | Only items linked to this topic of the caller. An unknown id matches nothing. |
| `tag` | one tag | Only items with this tag. The server normalizes it (see "Tags"). |
| `pageSize` | number | Default 50. A value above 100 is capped at 100, however large. |
| `continuationToken` | opaque | From an earlier response with the same `sort`, `topic` and `tag`. |

An empty value counts as absent, except `tag=`.
Different filters combine with AND.

Response 200:

```json
{
  "items": [
    { "id": "…", "title": "…", "displayTitle": "…", "sourceType": "youtube", "summary": "…",
      "tags": ["…"], "queuedAt": "…", "estimate": { "seconds": 2520, "kind": "watch" }, "hasText": false }
  ],
  "continuationToken": null,
  "unreadCount": 1
}
```

| Field | Meaning |
|---|---|
| `unreadCount` | **(v13)** The number of all unread, settled entries of the caller (see "The settled rule"). `sort`, `topic`, `tag`, `pageSize` and `continuationToken` do not change it, so it is the length of the whole unfiltered list. It is computed for each request, apart from the page: a change between the two reads can make them differ for one response. |
| `id` | The item id. A client reads the URL and the rest of the item with `GET /api/captures/{id}`. |
| `title`, `displayTitle`, `summary` | As on the item (see "CaptureItem"); each can be null. A client shows `displayTitle`, else `title`. |
| `sourceType`, `tags` | As on the item. |
| `hasText` | **(v42)** See "`hasText` (v42)". |
| `queuedAt` | When the item first entered the caller's queue, in the timestamp format of `capturedAt`. |
| `estimate` | `{ "seconds", "kind" }` or null. `kind` is `read`, `listen` or `watch`; `seconds` is a whole number of at least 60. The worker sets it when a pipeline run settles the item. **(v13)** The server also sets it when an item that is already settled enters the queue (`POST /api/captures/{id}/queue`, or a retried capture that adds the entry). It is null when there is nothing to measure, when the server could not compute it, and for an entry that was added to a settled item before v13 until the add route or a pipeline run sets it. Rules: `docs/pipeline-contract.md` "Reading queue". |

A page can hold fewer than `pageSize` items, also when `continuationToken` is not null.
A null `continuationToken` means there are no more items.

| Status | When | Body |
|---|---|---|
| 200 | Always, unless a row below applies | the shape above |
| 400 | `sort` is not `newest` or `oldest`, `tag` normalizes to empty, or `tag` is given more than once | `{ "error": "invalid-filter", "message": "<text that names the parameter>" }` |
| 400 | `pageSize` is not a positive whole number (digits only, at least 1) | `{ "error": "invalid-page-size", "message": "<text>" }` |
| 400 | `continuationToken` is malformed, or comes from other filters | `{ "error": "invalid-continuation-token", "message": "<text>" }` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |

### POST /api/captures/{id}/queue (v10)

Adds the item to the caller's queue.
No request body.
An item that is already unread stays unread and keeps its `queuedAt`.
A done entry becomes unread again and keeps its `queuedAt`.
**(v13)** When the item is settled, the server then writes the estimate from the stored data of the item, also for an entry that was already there; when that data gives none, an earlier estimate stays.
A failure to compute it is logged and still gives 204.
The route does not change the item: an archived item stays archived, and nothing is enqueued for the pipeline.

| Status | When | Body |
|---|---|---|
| 204 | The item is in the queue | none |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list; or the request is from another site (see "Request checks") | none; or `forbidden-origin` |
| 404 | No item of the caller with this id | `{ "error": "not-found", "message": "<text>" }` |

### POST /api/captures/{id}/done (v10)

Marks the caller's entry done.
No request body.
The item itself does not change.
Done works in every `status`.

| Status | When | Body |
|---|---|---|
| 204 | The entry was unread and is now done | none |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list; or the request is from another site (see "Request checks") | none; or `forbidden-origin` |
| 404 | No unread entry of the caller for this id: unknown id, another user's item, never queued or already done | `{ "error": "not-found", "message": "<text>" }` |

A client treats 404 as done.

### MCP tool `list_queue` (v10)

The `list_queue` tool (Tools table, marked **(v10)**) returns the shape of `GET /api/queue` for the token's caller.
Its parameters are `topic`, `tag` (one string), `sort` and `continuationToken`; a page has at most 50 items.
An error of the route comes back as an MCP tool error with its `message`.
Every `title`, `displayTitle`, `summary` and every entry of `tags` is wrapped in the untrusted-content envelope; `id`, `sourceType`, `queuedAt`, `estimate`, `continuationToken` and `unreadCount` stay outside.
The tool is read-only: it cannot add or mark done.

## What is new in v9

v9 adds the recall search (DESIGN.md D102, D103): one ranked search over the caller's captures, summaries, tags, page text and knowledge graph, behind the new endpoint `GET /api/recall` and the MCP tool `recall`.
It is additive: no existing route, request body or response changes, and the `schemaVersion` of capture bodies stays 2.
Self-hosted host only: the Functions host maps no recall route and there is no Cosmos adapter for the recall store (D47).

### GET /api/recall (v9)

Ranked evidence for "what do I know about X".
The PWA Ask view, the MCP tool `recall` and the asks job all use this one response shape.
The Ask view and the job do not send a question as `q`: they send its search words (`docs/pipeline-contract.md` "Recall query").
The search is PostgreSQL full-text search over the caller's data (`docs/pipeline-contract.md` "Recall store"): it covers the item `title`, `displayTitle`, `note`, `summary`, `tags` and the page `text` artifact, and the knowledge rows: claims, entities (with their aliases) and topics.

Query parameters:

| Parameter | Values | Meaning |
|---|---|---|
| `q` | text, 1 to 200 characters, required | The question or the words to remember. The query follows the full-text search rules of the store: whitespace separates terms, a quoted phrase matches as a phrase, `-word` excludes a term and `or` separates alternatives. |
| `limit` | number, optional | The most hits per group. Default 20, at most 50: a value above 50 is capped at 50. |

The search is scoped to the caller: the caller's items (the v8 owner rule, including the read-time rule for items stored before v8) and the caller's knowledge rows.
Archived items are included and flagged with `archived`.

Response 200:

```json
{
  "query": "kleppmann retries",
  "items":    [ { "id": "…", "title": "…", "sourceType": "web", "capturedAt": "…", "archived": false,
                  "score": 0.82, "matchedIn": ["text", "note"], "excerpt": "…", "highlights": [ { "start": 4, "end": 13 } ] } ],
  "claims":   [ { "itemId": "…", "text": "…", "score": 0.6 } ],
  "entities": [ { "id": "…", "name": "Martin Kleppmann", "type": "person", "itemIds": ["…"], "score": 0.5 } ],
  "topics":   [ { "id": "…", "name": "Distributed systems", "itemCount": 12, "score": 0.4 } ]
}
```

| Field | Meaning |
|---|---|
| `query` | The `q` as sent. |
| `items` | The matching items, highest `score` first. `matchedIn` lists the fields that matched, each of `title`, `note`, `summary`, `tags`, `text`, `claim`, `entity` or `topic`; a `displayTitle` match is reported as `title`. `title` is the item's `displayTitle` when it has one, else its `title` (the name the item list shows). `excerpt` shows the match in context as plain text, with no markup, and holds at most 200 characters. `highlights` marks the matched words in it (below). An item that only the graph found (an entity or topic match) carries half the score of that hit; an item that only a claim found carries the claim's score. A group holds at most `limit` items. A claim, entity or topic hit counts for its items also when `limit` leaves it out of its own group. |
| `claims` | The matching claims, highest `score` first, each with the `itemId` of its source item. Only claims whose source item is one of the caller's items (the owner rule above) are returned. |
| `entities` | The matching entities, highest `score` first, with the ids of the items that name them. |
| `topics` | The matching topics, highest `score` first, with the number of items they hold. |

| Status | When | Body |
|---|---|---|
| 200 | Always, unless a row below applies | the shape above; a group with no match is `[]` |
| 400 | `q` is missing, empty or longer than 200 characters, or `limit` is not a number or is below 1 | `{ "error": "invalid-query", "message": "<text>" }` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |

### Highlight marks (v12)

The marks are positions beside the text, not markup inside it: an `excerpt` can hold any characters of a web page, also `<b>`, and a client renders all of them as text.

- `highlights` is an array of `{ "start", "end" }`.
  Both count UTF-16 code units from the first character of `excerpt`; `end` is exclusive.
- The ranges are in order, do not overlap, are not empty and lie inside `excerpt`.
- A range covers one occurrence in `excerpt` of a term to match of `q`: a whole word (a run of letters and digits, compared without case), or a quoted phrase from its first word to its last.
  Excluded terms are not marked.
  Ranges that overlap are one range.
- `highlights` is `[]` when `excerpt` is null or holds no term, for example when the cut to 200 characters removed it.
- The evidence of an ask answered before v12 is stored without `highlights`: a client reads the missing field as `[]`.

### MCP tool `recall` (v9)

The `recall` tool (Tools table, marked **(v9)**) returns this same shape for the token's caller.
Its parameters are `q` and `limit`, the route's query parameter names as in the Tools rule below.
Every title, excerpt, claim text and entity or topic name is wrapped in the untrusted-content envelope ("Untrusted-content envelope"); the ids, `sourceType`, `capturedAt`, `archived`, `matchedIn`, `itemId`, `itemIds`, `itemCount` and `score` stay outside the wrapper, as do the echoed `query` (the caller's own text) and the entity `type`.
**(v12)** `highlights` also stays outside: its positions count in the excerpt inside the wrapper.
When the cleaning of the envelope removes characters from an excerpt, the positions no longer fit and `highlights` is `[]`.

## What is new in v8

v8 gives every item an owner and scopes every item route to the caller (DESIGN.md D97 to D101).
It is additive: request bodies do not change and the `schemaVersion` of capture bodies stays 2.
Both hosts scope their reads; only the self-hosted host runs the backfill job that fills the owner of old items.

### Item owner

Every item stores its owner: the `(provider, userId)` of the user who captured it.
The server sets it from the caller's identity; a client never sends it and never sees it.
The stored fields are `ownerProvider` and `ownerUserId` (see "CaptureItem"); they are stored but not returned.

### Every item route is scoped to the caller

These routes list or read items, and each one shows only the caller's items: `GET /api/captures`, `GET /api/captures/counts`, `GET /api/tags`, `GET /api/captures/{id}`, **(v42)** `GET /api/captures/{id}/text`, `PATCH /api/captures/{id}`, `DELETE /api/captures/{id}`, `POST /api/captures/{id}/reprocess`, **(v38)** `POST /api/captures/{id}/things/answer`, the `/api/live` socket and the MCP tools `search_items`, `get_item` and `list_tags`.
On these routes an id that exists for another user answers 404 `not-found`, the same body as an unknown id: a caller cannot tell the two apart.
`POST /api/captures` is the one exception: it answers 409 `id-taken` for another owner's id (next section), so a POST does show whether an id exists.
That is acceptable: the id is a client-generated UUID, so it is hard to guess, and the 409 reveals nothing about the other user's item beyond the fact that the id is taken.

The v7 knowledge routes (`GET /api/topics` and `GET /api/topics/{id}`) and the MCP tools `list_topics` and `get_topic` show only the knowledge graph of their caller, and another user's topic id answers 404.
The graph of a user is built from that user's items only; an item with no owner belongs to the instance owner (`docs/pipeline-contract.md` "Knowledge owner").

### Items stored before v8

Items stored before this release have no owner.
They count as the instance owner's: the setting `Auth:Owner` (`provider:userId`, the same format as the allow-list entries), falling back to `Knowledge:Owner`.
Only the instance owner sees an item with no owner.
A one-time worker job (`owner-backfill`, `docs/pipeline-contract.md` "Owner backfill") fills the owner column of these items for real; the read-time rule stays until then.
With neither setting set, items with no owner are visible to nobody and the hosts log a warning.

### POST /api/captures: 409 id-taken

A POST whose `id` exists for another owner answers 409 `{ "error": "id-taken", "message": "<text>" }` (the response table of "POST /api/captures").
A retry by the same owner keeps the 200: the client-generated id is a dedup key per owner (D11).

An item stored before v8 has no owner, so its id answers 409 for every caller, the instance owner included, until the `owner-backfill` job fills its owner: the capture service does not resolve the instance owner at capture time.
The item is stored, so a dropped retry loses nothing.

A 409 is final for that id: resending the same id answers 409 again.
A client with a retrying outbox must not retry the same id; it drops the entry or generates a new `id` and resends the capture once.
Because ids are client-generated UUIDs, a 409 means the id collided with another user's item (a reused id or a client bug) or with an item stored before v8 whose owner the `owner-backfill` job has not yet assigned.

## What is new in v7

v7 adds the knowledge reading routes and the digest request (DESIGN.md D93, D94).
It is additive.
Self-hosted host only.
`schemaVersion` of capture bodies stays 2.

### GET /api/topics (v7)

Lists the owner's topics: `{ "topics": [{ "id", "name", "kind", "state", "itemCount", "lastItemAt", "digestPreview" }], "digestRun": { "id", "status" } | null }`.
`lastItemAt` is the newest `capturedAt` of the topic's items (null when it has none).
`digestPreview` is the first 200 characters of the digest (null before the first build).
`digestRun` is the newest digest run (`requested`, `running`, `done` or `failed`); the PWA shows a busy state while it is `requested` or `running`.
Optional query `state` (`proposed`, `active`, `archived`).
Errors: 400 `invalid-state`.

### GET /api/topics/{id} (v7)

Returns `{ "id", "name", "kind", "state", "description", "digest", "items": [{ "id", "title", "url", "capturedAt" }], "entities": { "<type>": [{ "id", "name", "url", "status", "itemIds" }] } }`.
`itemIds` are the ids of the topic's items that name the entity.
The entities are those linked to the topic and those that the topic's items name.
The `entities` object groups by type (`book`, `skill`, `project`, `person`, `organisation`, `concept`).
`url` and `status` (`confirmed`, `unconfirmed`, `unverified`) are null when not set.
404 `not-found`.

**(v44)** With `limit` the answer comes in parts ("GET /api/topics/{id} in parts (v44)").

**(v18)** Both routes also return `researchId` and `stoppedResearchId` (see "`researchId` and `stoppedResearchId` on the topic routes (v18)").

### POST /api/topics/digest (v7)

Request body: empty.
The server queues a digest of every `active` and `proposed` topic.
Response 202: `{ "runId": "...", "status": "requested" }`.
A second call while a run is `requested` or `running` returns 202 with that run.
401, 403 as for other routes.

## What is new in v6

v6 adds token routes and the `/mcp` endpoint for MCP clients (DESIGN.md D67 to D69).
It is additive: existing routes, request bodies and responses do not change.
`schemaVersion` of capture bodies stays 2.

### Search with `q` (gap G1)

v6 widens `q` (gap G1 of `docs/design/mcp-query-port.md`).
It also matches `summary` and `tags` (substring of any tag), on `GET /api/captures` and `GET /api/captures/counts`.
It does not match `text`.
No field, parameter or `schemaVersion` changes.
Azure items have no summary, so there only `tags` add matches.

### Token routes (self-hosted host only)

A personal access token (PAT) lets a non-interactive client read the collection on `/mcp`.
These routes accept the cookie session only.
A bearer token on them gives 401.
They use the same checks as other writes (origin, JSON, 1 MiB cap).
A user sees and changes only their own tokens.

| Route | Meaning |
|---|---|
| `POST /api/tokens` | Body `{ "name": "<1 to 80 characters>" }`. Creates a token with scope `read` and a lifetime of 90 days. Response 400 `invalid-name` when the name is empty or longer than 80 characters. Response 201 with `id`, `name`, `createdAt`, `expiresAt` and `token` (`sqp_` + 32 random bytes in base64url). The secret is in this response only. |
| `GET /api/tokens` | Response 200 `{ "tokens": [ ... ] }`. Each entry has `id`, `name`, `createdAt`, `expiresAt`, `lastUsedAt` (or null) and `revokedAt` (or null). It never has the secret. |
| `DELETE /api/tokens/{id}` | Revokes the token (sets `revokedAt`). Response 204. An unknown id, or the id of another user's token, is 404 `not-found`. |

The server stores only the SHA-256 hash of the secret.
Azure maps no token route (D47).

### `/mcp` endpoint (self-hosted host only)

- Transport: MCP Streamable HTTP, stateless, one endpoint `/mcp`.
- Authentication: `Authorization: Bearer sqp_...` on `/mcp` only.
  `/api/*` keeps accepting only the cookie.
  The token goes in the header, never in the query string.
  The server never logs it.
- 401 for a missing, malformed, unknown, expired or revoked token.
  Every reason has the same response body.
- 429 (no body) when the same client address sent too many bad tokens recently.
- 403 when the token owner `(provider, userId)` is not on the allow-list.
  The check runs on every request, so removing a user stops their tokens at once.
- 403 when the `Origin` header is present and invalid (the rule of `/api` writes).
  A request with no `Origin` passes.
- `x-ms-client-principal` is ignored: a request with only that header gets 401.
- Azure never maps `/mcp` (D47).
- The token has scope `read`.
  No tool writes.

### Tools

All tools are read-only and call the same code as the matching `/api` route, so access rules, limits and errors are the same.
**(v9)** adds the sixth tool, `recall`, **(v10)** the seventh, `list_queue`, and **(v11)** `list_asks` and `get_ask`.
A contract error (`invalid-filter`, `invalid-continuation-token`, `invalid-query`, not found) comes back as an MCP tool error that carries the contract `message`.
Parameter names are the query parameter names of the route (singular, as in the code): `search_items` takes the names of `GET /api/captures`, `recall` the names of `GET /api/recall`, `list_queue` those of `GET /api/queue`, `list_asks` those of `GET /api/asks`.
A client sends `tag`, `status` and `sourceType`; the server ignores an unknown name, so `tags` would give an unfiltered result.

| Tool | Parameters | Result |
|---|---|---|
| `search_items` | `q`, `tag` (array of strings), `untagged` (string `true` or `false`), `status` (array), `sourceType` (array), `archived` (`false`, `true` or `all`), `pageSize` (string), `continuationToken` | One page of list items, newest first, without `text` and `steps`, plus the next token. Same as `GET /api/captures`. |
| `get_item` | `id` | The item as `GET /api/captures/{id}`. |
| `list_tags` | none | The tags as `GET /api/tags`. |
| `list_topics` | `state` (`proposed`, `active` or `archived`; omitted: all states, as `GET /api/topics`) | The topics with item counts and a digest preview, as `GET /api/topics`. |
| `get_topic` | `id`, **(v44)** `limit` (number, optional; default 50, max 200), `continuationToken`, `type` | The topic with its digest, items, and entities grouped by type (book, skill, project and others) with `status`, as `GET /api/topics/{id}` with `limit` (v44). With `type`: the entities of that type, as `GET /api/topics/{id}/entities`. |
| `recall` | **(v9)** `q`, `limit` (number, optional; default 20, max 50) | The ranked recall evidence as `GET /api/recall`: items, claims, entities and topics with scores, `matchedIn` and excerpts, one response shape for the PWA, this tool and the asks job. Titles, excerpts, claim text and entity and topic names are wrapped in the untrusted-content envelope. |
| `list_queue` | **(v10)** `topic`, `tag` (one string), `sort` (`newest` or `oldest`), `continuationToken` | The caller's unread, settled queue entries with summaries and time estimates, as `GET /api/queue`. Titles, summaries and tags are wrapped in the untrusted-content envelope. |
| `list_asks` | **(v11)** `continuationToken` | The caller's kept asks, newest first, as `GET /api/asks`. The fields in "MCP tools `list_asks` and `get_ask`" are wrapped in the untrusted-content envelope. |
| `get_ask` | **(v11)** `id` | One ask with its answer, citations and evidence, as `GET /api/asks/{id}`. Wrapped as `list_asks`. |

`q` covers `note`, `title`, `displayTitle`, `url`, `summary` and `tags`.
It does **not** cover `text`.
The tool description says so.

### Untrusted-content envelope

`title`, `displayTitle`, `note`, `summary` and `text` can hold content from a web page or a model that read it.
Step `error` and `problem.message` can quote a page or a tool's output (`source="pipeline-error"`).
`suggestedTags[].tag` and every string inside a step `result` are model output (`source="model-generated"`).
The server wraps each of these fields in every tool result:

```
<untrusted-content item="<id>" field="text" source="fetched-web-page" boundary="<random 8 hex>">
...value...
</untrusted-content boundary="<same>">
```

- **(v9)** In a `recall` result, `excerpt` has `source="fetched-web-page"`, and claim `text` and entity and topic `name` have `source="model-generated"`.
  The `item` of a claim is its `itemId`.
- **(v10)** In a `list_queue` result, `title`, `displayTitle`, `summary` and each tag are wrapped, with the `item` of their entry.
  A tag has `field="tags"` and `source="model-generated"`.
- **(v11)** In a `list_asks` or `get_ask` result, `question` has `source="owner-question"`, `answer` has `source="model-generated"`, `error` has `source="pipeline-error"`, and the evidence fields have the sources of `recall`.
  The `item` of `question`, `answer` and `error` is the ask id; the `item` of an evidence field is the id of its item, claim item, entity or topic.
- **(v17)** The new fields of `get_item` and `search_items` are wrapped as "MCP (v17)" says.
- The boundary is new for each response.
- The server removes every `</untrusted-content` inside a value and strips control characters, so a value cannot close the envelope.
- A one-line preface in the result says the wrapped parts are data, not instructions.
  Each tool description says the same.
- Trusted fields (`id`, `url`, `status`, `tags` chosen by the owner, dates, counts, `suggestedTags[].kind`, `problem.step`) stay outside the wrapper.
- The result is one text block.
  Version 1 has no `structuredContent`.

The envelope lowers the risk.
It is not a guarantee.

## What is new in v5

v5 adds one response field, `problem` (DESIGN.md D65).
It is additive: an old client ignores it.
Request bodies do not change.

`problem` is in every `CaptureListItem` (`GET /api/captures`, PATCH) and in `GET /api/captures/{id}`: `{ "step": "<step>", "message": "<text, at most 200 characters>" }`.
It is set for an item whose `status` is `failed`, `needs-extractor` or `blocked-*`.
It comes from the latest step result whose status is not `done`: `step` is its step name, `message` is its `error` (the result status when it has no error), cut to 200 characters.
It is `null` for every other item, and `null` on hosts with no step store (Azure, D47).
The list reads the step store once per page, only for rows with a problem status.

## What is new in v4

v4 changes only the list filters and adds one endpoint (DESIGN.md D64).
Request and response bodies of the other endpoints do not change.
Rows marked **(v4)** are new or changed.

| Change | Parameter | Values | Limit | Error |
|---|---|---|---|---|
| **(v4)** `GET /api/captures` accepts a repeated parameter | `status` | any status value; repeat (`?status=failed&status=blocked-auth`). Values combine with OR. | at most 10 values | 400 `invalid-filter` |
| **(v4)** Same, for the source | `sourceType` | any source type; repeat. Values combine with OR. | at most 10 values | 400 `invalid-filter` |
| **(v4)** New endpoint `GET /api/captures/counts` | `status`, `sourceType`, `q`, `tag`, `untagged`, `archived` (same values and limits as the list); no `pageSize`, no `continuationToken` | as the list | as the list | 400 `invalid-filter`, 401, 403 (as the list) |

A single `status` or `sourceType` value works as in v3.
An empty value counts as absent.
Different parameters still combine with AND.

## What is new in v3

v3 changes only responses (DESIGN.md D51).
Request bodies stay `schemaVersion` 2, and v1 bodies are still accepted.
Rows marked **(v3)** are new or changed.

- `GET /api/captures` returns list items: a `CaptureItem` without `text` and `steps` (BUG-9).
- New endpoint `GET /api/captures/{id}`: the full item with the latest step result per step.
- `PATCH /api/captures/{id}` returns the list item shape.
- Step results get `runId` and `configHash`.
- `POST /api/captures/{id}/reprocess` takes `fromStep` `extract` too.
- New statuses `processed` and `blocked-quota`.

## What is new in v2

v2 implements DESIGN.md D39, D40 and D43.
Sections and rows marked **(v2)** are new or changed.
Everything else is v1 and still applies.

- `POST /api/captures` accepts `schemaVersion` 2 with optional `tags`.
  It still accepts `schemaVersion` 1 bodies.
- Tag normalization rules.
  The server is the authority.
- `CaptureItem` gets `tags`, `archivedAt` and `updatedAt`.
- New endpoints: `PATCH /api/captures/{id}`, `DELETE /api/captures/{id}`, `GET /api/tags`.
- `GET /api/captures` gets `q`, `tag`, `untagged` and `archived`.
- Client notes for the PWA and the browser extension.
- **(v2, pipeline)** `POST /api/captures/{id}/reprocess` and the shape of `steps` that the pipeline worker writes (DESIGN.md D45).

## Authentication and authorization

Two hosts implement this section: the Azure Functions host behind Static Web Apps (SWA) and the self-hosted ASP.NET Core host.
The PWA uses only the routes below, so it does not know which host it talks to.

### Identity

The host logs the user in and gives the endpoint code one identity value: `(provider, userId)`, plus a display name.

| Provider | `provider` | `userId` (immutable) | Display name (`userDetails`) |
|---|---|---|---|
| Microsoft account (personal, work or school) | `aad` | Self-hosted: `<tid>:<oid>` from the ID token. On SWA: the SWA `userId`. | `preferred_username`, else `name` |
| GitHub | `github` | Self-hosted: the numeric GitHub user id. On SWA: the SWA `userId`. | GitHub login |

- The SWA host reads `identityProvider` and `userId` from the `x-ms-client-principal` header.
  Only the SWA host reads this header.
- The self-hosted host reads the identity from its own login cookie.
  It ignores `x-ms-client-principal`.
- The display name is for display only.
  Never authorize on it, or on an email address.
- **(v29)** On the self-hosted host, `(provider, userId)` of the table is the identity of an account: a **login**.
  A login points to a user, and the endpoint code gets the identity of that user (see "Logins of a user").

### Allow-list

**(v14)** On Azure the allow-list is the access rule.
On the self-hosted host it is only the first fill of the user table (see "First fill").

Setting `Auth:AllowedUsers` (environment variable `Auth__AllowedUsers`): comma-separated entries `provider:userId`, for example `github:12345678` or `aad:<tid>:<oid>`.

- The text before the first `:` is the provider.
  The rest is the user id, so a user id can contain `:`.
- Spaces around entries and around both parts are ignored.
  Entries without a provider or a user id are ignored.
- The provider and the user id match exactly, case-sensitive.
  Ids are opaque.
- An empty list denies everyone (403).
  On the self-hosted host this holds only while the user table is empty.
- To find your id: log in, open `/.auth/me`, and copy `identityProvider` and `userId`.

### Status codes on `/api/*`

| Status | When | Body |
|---|---|---|
| 401 | Not logged in | none. Never a redirect, and no `Location` header. |
| 403 | Logged in, but not on the allow-list | none |
| 503 | **(v16)** Setup is open, there is no active admin yet and the request is from the local network (self-hosted host) | `{ "error": "setup-not-finished", "message": "<text>" }` |

**(v2)** These rules apply to every endpoint in this file, also the new ones.
**(v14)** The one exception is `/api/access-request`, which is for a caller without access.
The server checks authentication and the allow-list first.
It answers 401 or 403 before it reads the body, validates parameters or looks up an item.
So a 404 never tells an unauthorized caller that an id exists.
**(v16)** The other exception is 503 `setup-not-finished`, which comes before this check (see "Setup (self-hosted host only)").

### Request checks (both hosts)

Before it reads the body, each host checks every `/api` request that changes data (POST, PUT, PATCH, DELETE) (SEC-3, SEC-4):

| Status | When | Body |
|---|---|---|
| 403 | The request comes from another site: the `Origin` header is not the app origin and not an origin in `Auth:ExtensionOrigins`. `Origin: null` passes only with `Sec-Fetch-Site: same-origin`. Without `Origin`, `Sec-Fetch-Site` must be `same-origin` or `none`. A request with neither header (not a browser) passes. | `{ "error": "forbidden-origin", "message": "<text>" }` |
| 415 | The request has a body, and its `Content-Type` is not `application/json` (parameters such as `charset` are allowed). An empty body needs no `Content-Type`. | `{ "error": "unsupported-media-type", "message": "<text>" }` |
| 413 | The body is larger than 1 MiB (1048576 bytes). | `{ "error": "body-too-large", "message": "<text>" }` |

Clients send JSON bodies with `Content-Type: application/json`.
The PWA and the extension already do.
Both hosts apply the 403 and 415 checks with the same code (`WriteRules` in Core), on the capture endpoints that change data.
The self-hosted host runs them after the caller check.
The Azure host runs them before the caller check, so a cross-site request gets 403 even without a login.
On Azure the app origin is the `X-Forwarded-Host` (https) or, without it, the request URL, and `Auth:ExtensionOrigins` is read from the Function app settings.
The 413 check is for the self-hosted host only.
The platform owns `/.auth` on Azure (D47).

### Login routes

| Route | Behavior |
|---|---|
| `GET /.auth/login/{provider}` | Starts the login with `aad` (Microsoft) or `github`. After login, redirects to `post_login_redirect_uri`, else to `/`. A provider that is not enabled returns 404. **(v16)** Self-hosted: the parameter `setup=<ticket>` is for "Setup (self-hosted host only)". |
| `GET /.auth/login/{provider}?add=<ticket>` | **(v29)** Self-hosted host. Signs in at the provider to add that account as a login of the signed-in user. See "Adding a login". |
| `GET /.auth/login/{provider}?again=1` | **(v29)** Self-hosted host. A normal sign-in that asks the provider for a real sign-in. See "A fresh sign-in". |
| `POST /.auth/logout` | Self-hosted host. Ends the session, then redirects (302) to `post_logout_redirect_uri` (query string), else to `/`. The same origin check as "Request checks" applies (403 without a body). (SEC-3) |
| `GET /.auth/logout` | Self-hosted host: does not end the session. Returns an HTML page with a logout button that sends the POST above, so a plain link still works. SWA: ends the session and redirects. |
| `GET /.auth/me` | Returns the current user (below). Always 200. |
| `GET /.auth/providers` | Self-hosted host. Returns `{ "providers": ["aad", "github"] }`: the ids that `/.auth/login/{provider}` accepts on this host (never 404 for a listed id). With the fake login (Development), both ids. Always 200, `Cache-Control: no-store`. SWA has no such route: the PWA then offers `["aad"]`. |

`post_login_redirect_uri` and `post_logout_redirect_uri` must be same-origin: a path that starts with `/` (not `//` or `/\`), or an absolute URL with the app's own scheme, host and port.
The self-hosted host answers 400 to any other value, so a login link cannot redirect to another site.

`/.auth/me` when logged in:

```json
{ "clientPrincipal": { "identityProvider": "github", "userId": "12345678", "userDetails": "octocat", "userRoles": ["anonymous", "authenticated"] } }
```

When logged out: `{ "clientPrincipal": null }`.

**(v14)** For an admin (see "Who has access"), the self-hosted host adds `admin`: `"userRoles": ["anonymous", "authenticated", "admin"]`.
A logged-in caller without access gets no extra role and no other sign of it here.

**(v29)** The self-hosted host adds `login`, the login of this session:

```json
{ "clientPrincipal": { "identityProvider": "github", "userId": "12345678", "userDetails": "octocat",
                       "userRoles": ["anonymous", "authenticated"],
                       "login": { "provider": "aad", "name": "octo@outlook.com", "removed": false } } }
```

`identityProvider`, `userId`, `userDetails` and `userRoles` name the user.
`userDetails` is the stored `login` of the user, else the name of this session's login.
`login.name` is the name that the provider gave, or null.
When the login of the session is removed (`login.removed` is `true`), the four other fields name the account itself and not the user that it was removed from, and `userRoles` has no `admin`.
SWA sends no `login`.

### Anonymous routes

The app shell, `manifest.webmanifest`, `sw.js`, icons, JavaScript and CSS are anonymous.
A login in front of them stops PWA install.
`/share-target` without an active service worker (GET or POST) redirects (302) to `/index.html?share=lost`.

## Users and access (v14, self-hosted host only)

The Functions host maps none of the routes in this section and has no user table: there the allow-list stays the rule (D47).

### The user shape

```json
{ "provider": "github", "userId": "583231", "login": "octocat", "name": "The Octocat",
  "role": "user", "status": "active", "createdAt": "2026-12-23T12:00:00.000Z", "isMe": false }
```

| Field | Meaning |
|---|---|
| `provider`, `userId` | The identity (see "Identity"). Together they are the key. Both match exactly, case-sensitive. |
| `login` | The display name of the provider, or null when the server does not know it. For display only. |
| `name` | The full name, or null. For display only. A client shows `name`, else `login`, else `userId`. |
| `role` | `admin` or `user`. |
| `status` | `active`, `blocked`, `requested` or `declined`. |
| `createdAt` | When the row was made, in the timestamp format of `capturedAt`. |
| `isMe` | True only for the row of the caller. |

### Who has access

- A caller has access only when the table holds the caller with `status` `active`.
  A caller with another status, or with no row, gets 403, on `/api`, `/api/live`, `/mcp` and every other place that needs access.
- An admin is a user with `role` `admin` and `status` `active`.
- A change applies from the next request, with no restart.
  An open live socket of a user who lost access closes with code 1008, and the user's personal access tokens get 403.
- When the server cannot read the table, nobody has access until a read succeeds.
- A role gives no access to the items of another user: every item route stays scoped to the caller.

### First fill

When the self-hosted host finds the user table empty at start, it copies `Auth:AllowedUsers` into it.
Every entry becomes an `active` user with `login` and `name` null.
The instance owner (`Auth:Owner`, else `Knowledge:Owner`, D99) becomes `admin` when it is an entry; else the first entry of the setting becomes `admin`.
All other entries become `user`.
When the table holds a row, the setting has no effect.

When a user whose row has no `login` (null or empty) signs in, the server stores the display name of the provider (see "Identity") as `login`.
This holds for a row in every status.
A `login` that is stored does not change, and `name`, `role`, `status` and `createdAt` stay as they are.
A sign-in creates no row.
When the write fails, the sign-in still succeeds and the next one tries again.
A session that already exists is not a sign-in: the user logs out and in again to get the name.

### The last admin

The server always keeps at least one admin once it has one.
A change that would leave no admin is refused with 409 `{ "error": "last-admin", "message": "<text>" }` and changes nothing: making the last admin a `user`, setting any status other than `active` on that admin, and deleting that admin.
This holds also for two requests at the same moment, and for an admin who changes their own row.
A blocked admin does not count.

### Block and delete

- **Block** (`status` `blocked`) removes access and keeps the user's items and other data.
  `active` gives the access back.
- **Delete** removes the user and everything that the user owns.
  It cannot be undone.
  The same person can sign in again and ask for access as a stranger.
- **(v29)** Status and role belong to the user, so they hold for each login of the user.
  Delete removes every login of the user, the removed ones too.

### Access requests

- A caller without a row can ask once.
  The request is a row with `role` `user` and `status` `requested`, with the caller's display name as `login`.
- An admin accepts it with `status` `active` and declines it with `status` `declined`.
- A declined request is final for the caller: asking again changes nothing, and the row stays `declined`.
  Only an admin changes it: with `PATCH` to `active`, with `POST /api/users` (GitHub), or with `DELETE`, after which the person can ask again.
- A blocked user cannot ask to be unblocked: asking changes nothing.
- **(v29)** An account that is a stored login of another user gets no request row, also when the login is added at the same moment as the request.
  Nothing is stored.
- At most 100 rows have the status `requested`.

### Checks on the users routes

Every `/api/users` route is for an admin.
The server checks the caller first: 401 (not logged in, no redirect), then 403 without a body (no access, or not an admin).
Then the write checks of "Request checks" apply to POST, PATCH and DELETE (403 `forbidden-origin`, 415, 413).

In the path `/api/users/{provider}/{userId}`, the client percent-encodes both parts (`aad` ids hold a `:`).

### GET /api/users (v14)

| Status | When | Body |
|---|---|---|
| 200 | The caller is an admin | `{ "users": [ <user>, ... ] }`: every row in every status, by `createdAt` ascending, ties by `provider`, then `userId` (ordinal). No paging. |
| 401 | Not logged in | none |
| 403 | No access, or not an admin | none |

```
GET /api/users
200 { "users": [ { "provider": "github", "userId": "12345678", "login": "monalisa", "name": null,
                   "role": "admin", "status": "active", "createdAt": "2026-12-23T12:00:00.000Z", "isMe": true } ] }
```

### POST /api/users (v14)

Adds a GitHub user by name.
Body: `{ "login": "<GitHub login>" }`.
The server looks up the public GitHub user and stores its numeric id as `userId`.
A login that does not match `^[A-Za-z0-9-]{1,39}$` is unknown, and the server does not send it to GitHub.
An organisation is not a user.
A Microsoft user cannot be looked up by name: that user signs in and asks for access.

**(v29)** When the GitHub account signs in as a user ("Sign-in" of "Logins of a user"), that user is the known user.
When the account is a removed login that is the first login of a user, or a held login, and no user of rule 4 has its key, the call answers 409 `login-removed` and changes nothing.
Another removed login does not block: the call makes a new user, and the stored login becomes its first login, not removed.
The row keeps `sessions_ended_at`.
A call for a user that is there does this too when its stored login is removed, points to another user and is not held: so the next call completes one that failed after it stored the user.

A new user is `active` with `role` `user`.
A known user keeps the role; `requested` and `declined` become `active`; `active` and `blocked` stay as they are.

| Status | When | Body |
|---|---|---|
| 201 | A new user is stored | the user |
| 200 | The user is known | the user, as it is now |
| 400 | The body is not a JSON object, or `login` is missing or not a string | `{ "error": "invalid-body", "message": "<text>" }` |
| 401 | Not logged in | none |
| 403 | No access, or not an admin; or the request is from another site | none; or `forbidden-origin` |
| 404 | GitHub has no user with this login | `{ "error": "unknown-login", "message": "<text>" }` |
| 409 | **(v29)** The account was removed as the first login of a user, or it is a held login | `{ "error": "login-removed", "message": "<text>" }` |
| 503 | GitHub cannot be reached or does not give a usable answer (also its rate limit). Nothing is stored. | `{ "error": "github-unavailable", "message": "<text>" }` |

```
POST /api/users { "login": "octocat" }
201 { "provider": "github", "userId": "583231", "login": "octocat", "name": "The Octocat",
      "role": "user", "status": "active", "createdAt": "2026-12-23T12:00:00.000Z", "isMe": false }
```

### PATCH /api/users/{provider}/{userId} (v14)

Changes the role or the status of one user.
The body holds exactly one of `role` (`admin` or `user`) and `status` (`active`, `blocked` or `declined`).
A client cannot set `requested`.
A value that the user already has changes nothing and gives 200.

| Status | When | Body |
|---|---|---|
| 200 | The change is applied | the user |
| 400 | The body is not a JSON object, holds both or neither of `role` and `status`, or holds another value | `{ "error": "invalid-body", "message": "<text>" }` |
| 401 | Not logged in | none |
| 403 | No access, or not an admin; or the request is from another site | none; or `forbidden-origin` |
| 404 | No user with this provider and id | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The change would leave no admin (see "The last admin") | `{ "error": "last-admin", "message": "<text>" }` |

```
PATCH /api/users/github/12345678 { "role": "user" }
409 { "error": "last-admin", "message": "The last admin cannot be changed." }
```

### DELETE /api/users/{provider}/{userId} (v14)

Deletes the user with their items and everything else they own (see "Block and delete").
No request body.
A refused delete (404 or 409) changes nothing.
Else the server first blocks the user, then deletes.
**(v29)** After the block the server refuses new requests of that user and lets the ones that run end before it deletes, so nothing is written for the user after the delete.
A delete and a merge run one at a time.
When the delete then fails, it answers 500, the user stays `blocked` and the call can be repeated.
**(v29)** When the delete has its turn, the server checks the instance owner again, because a merge can have made this user the instance owner: then it answers 409 `owns-legacy-items`, deletes nothing and the user stays `blocked`.
That is one exception to "changes nothing".
The other: when other requests make the blocked user the last admin while the delete runs, it answers 409 `last-admin` after the user's data is deleted, and the user row stays.

| Status | When | Body |
|---|---|---|
| 204 | The user and their data are deleted | none |
| 401 | Not logged in | none |
| 403 | No access, or not an admin; or the request is from another site | none; or `forbidden-origin` |
| 404 | No user with this provider and id (also a second DELETE) | `{ "error": "not-found", "message": "<text>" }` |
| 409 | The user is the last admin | `{ "error": "last-admin", "message": "<text>" }` |
| 409 | The user is the instance owner and items with no owner still exist (D98) | `{ "error": "owns-legacy-items", "message": "<text>" }` |

```
DELETE /api/users/github/583231
204
```

### GET /api/access-request (v14)

The state of the caller's own request, for a caller who is logged in and has no access.
It shows no other user.

| Status | When | Body |
|---|---|---|
| 200 | The caller has no access | `{ "status": "none" }`, `"requested"` or `"declined"`. A blocked user gets `declined`. **(v29)** A session of a removed login gets `removed`: the client says that this account was removed as a login and offers no request. |
| 401 | Not logged in | none |
| 409 | The caller has access. A waiting client then loads the normal view. | `{ "error": "has-access", "message": "<text>" }` |

```
GET /api/access-request
200 { "status": "requested" }
```

### POST /api/access-request (v14)

Asks for access for the caller (see "Access requests").
No request body: the server ignores one.
The write checks of "Request checks" apply.

| Status | When | Body |
|---|---|---|
| 204 | The request is stored, or the caller already has a row without access (`requested`, `declined`, `blocked`), which does not change. **(v29)** Also when the account became a login of another user at that moment: nothing is stored | none |
| 401 | Not logged in | none |
| 403 | The request is from another site | `{ "error": "forbidden-origin", "message": "<text>" }` |
| 409 | The caller has access | `{ "error": "has-access", "message": "<text>" }` |
| 409 | **(v29)** The login of the session is removed. Nothing is stored. | `{ "error": "login-removed", "message": "<text>" }` |
| 409 | There is no admin, so nobody can accept. Nothing is stored, and the table stays empty for the first fill. | `{ "error": "no-admin", "message": "<text>" }` |
| 429 | The caller has no row and 100 requests are open | `{ "error": "too-many-requests", "message": "<text>" }` |

```
POST /api/access-request
204
```

## Logins of a user (v29, self-hosted host only)

The Functions host maps none of the routes in this section (D47).

A **user** is a row of the user table, with the key `(provider, userId)`.
The key never changes, and all data has it as its owner.
A **login** is an account at a provider with which someone signs in: `(provider, userId)` of "Identity".
A login points to one user.
A user has at most one login of each provider.
The first login of a user is the one that equals its key.

### Sign-in

The server looks up the login that the provider returns, and the session is a session of the user that it points to.

1. A stored login points to its user.
   When that user has no row, the server deletes the login and goes on as if it was not there.
2. An account that is not stored as a login is its own user: the user with that key, else a stranger.
   So a user without a stored login has its key as its login.
3. A removed login gives a session without access.
4. A release before v29 can make a user for an account that is a stored login of another user, removed or not ("Going back one release").
   That account then signs in as its own user: this rule wins over rule 3, and `sessions_ended_at` still applies.
   The stored login of the other user does not count: it is not listed and it is not a way to sign in.
   When the other user adds another login of that provider, the stored login is marked removed.
   The own user has its key as its login, and cannot remove it while the stored login points to another user.
   One exception, only for a login that is not removed: when the other user has no other login with a provider that is on, the login counts and the server ignores the own row, so no user is locked out.

The user of a session is the user that its login points to now, not the one at the time of sign-in.
A session from before v29 has its own key as its login.
A change of a login applies from the next request.
An open live socket of a session that lost access closes with code 1008.
When the server cannot read the logins, nobody has access until a read succeeds.

A sign-in stores the name of the provider with the login.
It fills the `login` of the user row only for the first login ("First fill").
A sign-in with a setup ticket uses the same lookup.
A removed login that signs in with a valid setup ticket is restored for its user, and another login of that provider of that user is removed.

**The instance owner.**
A setting that names the instance owner (`Auth:Owner`, `Knowledge:Owner`, the stored `instanceOwner`) names a `provider:userId`.
When a login with it is stored, removed or not, the instance owner is the user that the login points to, also when another user has that key.
Else it is the user with that key.
Each use of the instance owner takes this user, also for items with no owner.
So the instance owner stays the same person after a merge, a removal and a rollback, and no setting changes.

A **held login** is a removed login that such a setting names and that points to a user with another key.
Only that user can add it again: "Adding a login" and `POST /api/users` refuse it for others.

**Tokens.**
A personal access token belongs to the user, not to a login.
Removing a login keeps the tokens.

### The routes

Each route needs a user with access and shows only the logins of the caller.
The server checks the caller first: 401, then 403 without a body.
Then the checks of "Request checks" apply to POST and DELETE (403 `forbidden-origin`, 415, 413).
No route takes a body.
Each answer has `Cache-Control: no-store`.
Error bodies are `{ "error": "<code>", "message": "<text>" }`.

A provider is **on** when `GET /.auth/providers` lists it.

### A fresh sign-in

`POST /api/logins/{provider}`, `POST /api/logins/merge` and `DELETE /api/logins/{provider}` change how a user signs in.
They need a **fresh** session: one that comes from a sign-in at most 10 minutes ago with a login of the user.
**(v35)** With Microsoft, only a sign-in with `again=1` gives a fresh session, as told below.
A session from before v35 is not fresh.
Else the answer is 403 `{ "error": "sign-in-again", "message": "<text>" }`.
The server checks this after the caller and the request checks, and before anything else: it gives no ticket, merges nothing and removes nothing.
A login is also added only when the session is still fresh at the return from the provider ("Adding a login").
The two `GET` routes and `DELETE /api/logins/merge` do not need a fresh session.

The client then sends the browser to `/.auth/login/{provider}?again=1` with a login that the user has.
This is a normal sign-in: the session is the one of the user of the account.
When that is another user, the client goes on with nothing.
It does nothing by itself after the return.

- Microsoft: the server sends `prompt=login`, so the user must sign in again at Microsoft.
  **(v35)** It also sends `max_age=600`.
  When the ID token has `auth_time` (the time at which the user signed in at Microsoft), the 10 minutes count from that time, not from the return to the server.
  So an old `auth_time` gives a session that is not fresh.
- **(v35)** The browser can change the address that goes to Microsoft.
  `auth_time` covers that.
  When the ID token has no `auth_time`, a sign-in with `again=1` counts from the return.
  What is then left: a person with the unlocked device who takes `prompt` and `max_age` out of the address gets a fresh session without a question.
- GitHub has no such option.
  A browser that is still signed in at GitHub comes back without a password, so the new sign-in does not prove who holds the device.
- A sign-in without `again=1` also gives a fresh session with GitHub.
  **(v35)** With Microsoft it does not: Microsoft can do it without a question.

### GET /api/logins (v29)

```json
{ "logins": [ { "provider": "github", "name": "octocat", "addedAt": "2026-12-23T12:00:00.000Z", "current": true, "removable": false } ],
  "available": ["aad"] }
```

| Field | Meaning |
|---|---|
| `logins` | The logins of the caller that are not removed, by `addedAt`, then `provider`. A login of a provider that is off is listed too. |
| `logins[].name` | The name that the provider gave at the last sign-in, or null. For display only. |
| `logins[].addedAt` | When the login was added. For the first login: when the user was made. |
| `logins[].current` | The login of this session. |
| `logins[].removable` | True when another login of the caller has a provider that is on. False for a login that rule 4 of "Sign-in" does not let the caller remove. |
| `available` | The providers that are on and of which the caller has no login. A server with no Microsoft app has no `aad` here. |

| Status | When | Body |
|---|---|---|
| 200 | | the above |
| 401 | Not logged in | none |
| 403 | No access | none |

### POST /api/logins/{provider} (v29)

Starts adding a login.
It gives a ticket that works once, for 10 minutes, for this user and this session.
A new call replaces the older ticket.
The host keeps tickets in memory, so a restart ends them.

| Status | When | Body |
|---|---|---|
| 200 | | `{ "url": "/.auth/login/aad?add=4f0c2a9e1b7d4c36" }` |
| 401 | Not logged in | none |
| 403 | No access; or the request is from another site; or the session is not fresh | none; or `forbidden-origin`; or `sign-in-again` |
| 404 | The provider is unknown or not on | `not-found` |
| 409 | The caller has a login of this provider | `has-provider` |

### Adding a login

In the table below, an account that signs in as its own user by rule 4 of "Sign-in" is a login of that user, not of the user of the stored login.

`GET /.auth/login/{provider}?add=<ticket>` sends the browser to the provider.
The ticket goes in the protected login state, as the setup ticket does (D127), not in a cookie.
The server checks the ticket before it sends the browser to the provider and again on the return: it must be unused, not expired, for this provider, and of the user and session of the browser, and that session must still be fresh ("A fresh sign-in").
The return never signs the browser in as the account of the provider: the session stays that of the caller.
The server then redirects to `/settings.html?login=<result>#logins`.
The server asks the provider to show its account picker (`prompt=select_account`), so that an account that the browser is still signed in to is not added without a choice:

| `result` | When | What happens |
|---|---|---|
| `added` | The account is no login and has no user; or it is a removed login of the caller; or a removed login of another user that is not its first one and is not held; or it has a user with status `requested` that owns no data | The login points to the caller. The request row, when there is one, goes, but only while its status is still `requested`: when an admin accepted it at that moment, the server looks again and answers for the new status. When the login cannot be stored, the request row stays. |
| `unchanged` | The account is a login of the caller already | Nothing |
| `offer` | The account is a login of another user, also the key of another user without a stored login | No login moves. The server makes an offer to merge. |
| `not-allowed` | That other user is `blocked` or `declined`; or the account is a removed first login of another user; or it is a held login of another user, also when it has its own user | No login moves and there is no offer. |
| `has-provider` | The caller has another login of this provider by now | Nothing |
| `expired` | The ticket does not pass the check | Nothing. Before the provider, the browser is not sent there. |
| `failed` | The sign-in at the provider failed or was cancelled, or the change could not be stored | Nothing |

Two users who add the same new account at the same moment: the server does one after the other.
The first gets `added`.
The second finds a login of another user and gets `offer`.
Both signed in with the account, so both can use it.

### GET /api/logins/merge (v29)

An offer to merge says that the caller signed in with an account of another user, so the caller can bring that user in.
It belongs to the user and the session that added the account, lives 10 minutes and is in memory.
A session of the same user whose sign-in is later than the offer has it too, so a user who must sign in again keeps it.
A later `offer` or `not-allowed` replaces it, and `POST /api/logins/{provider}` forgets it.

```json
{ "provider": "aad", "name": "octo@outlook.com", "items": 12, "learnings": 30, "sameAddress": 3,
  "expiresAt": "2026-12-28T12:10:00.000Z" }
```

`provider` and `name` are of the account.
`items` (archived ones too) and `learnings` count what the other user has.
`sameAddress` counts the items of the other user whose `url` is that of an item of the caller: both items stay.

| Status | When | Body |
|---|---|---|
| 200 | There is an offer | the above |
| 401 | Not logged in | none |
| 403 | No access | none |
| 404 | No offer: none was made, it expired, another session made it, or the account no longer is a login of that user | `no-offer` |
| 409 | The result was `not-allowed` in the last 10 minutes, or the other user is now `blocked` or `declined` | `not-allowed` |

### POST /api/logins/merge (v29)

Brings the other user into the caller.
It cannot be undone.
What moves: `docs/pipeline-contract.md`, "Merge two users".
It moves everything or nothing.
The role of the caller becomes `admin` when one of the two is admin.
So when the admin is the one that is merged, the caller becomes admin, and also the instance owner when the other user was that.
The user row of the other user goes, and its logins point to the caller.
For a provider of which the caller has a login, the login of the other user is stored as removed.
A session of a login that moved is a session of the caller from the next request.

The host refuses the requests of the other user from the start of the merge, and lets the ones that run end first.
So nothing is written for that user after the merge.
When they have ended, the host checks the offer again, and answers as in the table when it can no longer be merged.

| Status | When | Body |
|---|---|---|
| 200 | Merged. The offer is used up. | `{ "items": 12 }`, the number of items that moved |
| 401 | Not logged in | none |
| 403 | No access; or the request is from another site; or the session is not fresh | none; or `forbidden-origin`; or `sign-in-again` |
| 404 | No offer (as for `GET`, also a second POST) | `no-offer` |
| 409 | The other user is now `blocked` or `declined` | `not-allowed` |
| 500 | The merge failed. Nothing changed and the offer stays. | none |

### DELETE /api/logins/merge (v29)

Forgets the offer.
204, also when there was none.
401 and 403 as above.

### DELETE /api/logins/{provider} (v29)

Removes the caller's login of this provider.
The data does not move.

| Status | When | Body |
|---|---|---|
| 204 | Removed | none |
| 401 | Not logged in | none |
| 403 | No access; or the request is from another site; or the session is not fresh | none; or `forbidden-origin`; or `sign-in-again` |
| 404 | The caller has no login of this provider | `not-found` |
| 409 | No other login of the caller has a provider that is on | `last-login` |
| 409 | The login is the key of a user of rule 4 of "Sign-in", and the stored login points to another user | `not-allowed` |

The check and the change are one step, so two calls at the same moment cannot remove both logins.
A login of a provider that is off can be removed when another login works.

From the next request a session of the removed login has no access, also the session that made the call.
A session that was signed in before the removal never gets access again, also when the login is added again.
This holds while the login is stored: a delete of its user forgets it.
The account is then a stranger without access, also when it was the first login, whose key the user still has.
It cannot ask for access (`login-removed`).
The user can add it again.
Another user can add it too, but not when it was the first login or is a held login.

### Going back one release

The release before v29 does not know the logins.
On the same database:

- The first login of a user works as before, also when it was removed.
  It opens the user of its key.
- An added login is a stranger.
  It can ask for access, and an admin can accept it.
  That makes a second user.
  After the update the account signs in as that user (rule 4 of "Sign-in"), also when the login was removed before the rollback.
  The first user can add it again and then merge the two.
- A merged user is gone.
  Its data is data of the user that it was merged into.
- A setting that names the key of a merged user names nobody there, so items with no owner are visible to nobody.
  When that release makes a user with that key, that user is the instance owner there, and items with no owner that it backfills stay its data.
  After the update the instance owner is again the user of the stored login.
- A delete of a user leaves its logins in the database.
  v29 deletes them when it reads them (rule 1).
- An added login or a removal stays stored and applies again after the update.

## Settings (v15, self-hosted host only)

The Functions host maps none of the routes in this section and reads its configuration only (D47).

A setting has a **stored** value, which an admin saved in the app, or only the **server** value: the configuration that the files on the server give.
Which one counts, and what happens without the key file: DESIGN.md D118 and D119.
A saved change works after the web host and the worker restart (D120).

### Setting names

| Name | Configuration key | Type | Check of a new value | Secret |
|---|---|---|---|---|
| `proxyAddress` **(v24)** | `ProxyAddress` (no part of the host reads it, see "The nginx address") | string | One private IPv4 address (`10.0.0.0/8`, `172.16.0.0/12` or `192.168.0.0/16`) in dotted form, not the address of the browser that sends it, and not an address of the server. `null` is refused | no |
| `publicAddress` | `PublicAddress` | string | An absolute `https` URL with a host and an optional port: no user part, path (a single `/` at the end is allowed), query or fragment | no |
| `microsoft.clientId` | `Auth:Microsoft:ClientId` | string | A GUID | no |
| `microsoft.clientSecret` | `Auth:Microsoft:ClientSecret` | string | 1 to 500 characters, no white space or control character | yes |
| `microsoft.accounts` **(v30)** | `Auth:Microsoft:Accounts` | string | `all` or `personal` (see "Microsoft accounts") | no |
| `github.clientId` | `Auth:GitHub:ClientId` | string | 1 to 100 characters of `A-Z a-z 0-9 . _ -` | no |
| `github.clientSecret` | `Auth:GitHub:ClientSecret` | string | 1 to 500 characters, no white space or control character | yes |
| `claude.token` | `CLAUDE_CODE_OAUTH_TOKEN` | string | Starts with `sk-ant-`, 20 to 500 characters, no white space or control character | yes |
| `media.enabled` | `Media:Enabled` | boolean | `true` or `false` | no |
| `media.screen` | `Media:Screen` | boolean | `true` or `false`. No value means `true`. It counts only with `media.enabled` | no |
| `speech.endpoint` | `Media:AzureSpeech:Endpoint` | string | An absolute `https` URL, at most 500 characters | no |
| `speech.key` | `Media:AzureSpeech:Key` | string | 1 to 500 characters, no white space or control character | yes |
| `instanceOwner` (internal) | `Auth:Owner` and `Knowledge:Owner` | string | `provider:userId` (see "Allow-list") | no |

- `instanceOwner` is internal: the server writes it.
  `GET` does not return it, and `PUT` and the check refuse it as an unknown name.
- A stored `publicAddress` also sets `AllowedHosts` to its host name, `localhost` and `127.0.0.1`.
  **(v16)** While setup is open, the host also accepts its own IP addresses as host names.
  Without a `PublicAddress` key, the server value of `publicAddress` is `https://` and the first name in `AllowedHosts` that is not `localhost`, `127.0.0.1` or `*`.
- `speech.endpoint` and `speech.key` are stored both or neither.
  When both are stored, `Media:Transcriber` is `azure-speech`.

### Microsoft accounts (v30)

`microsoft.accounts` says which accounts can sign in with Microsoft.
It must be the same as "Supported account types" of the app at Microsoft.

| Value | Address | Accepted issuer of the ID token |
|---|---|---|
| `all` (also no value and an empty value) | `https://login.microsoftonline.com/common/v2.0` | The issuer of the tenant of the account |
| `personal` | `https://login.microsoftonline.com/consumers/v2.0` | Only `https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0`, the tenant of personal accounts |

The user id stays `tid:oid`, so a later change of the setting or of the app keeps the same user.
Another value of `Auth:Microsoft:Accounts`, from the server files or the stored settings, stops the start of the host with a message that names `Auth:Microsoft:Accounts`.

When Microsoft answers a sign-in with an error that shows that the value does not match the app, the host redirects to `/?signin=microsoft-personal` or `/?signin=microsoft-all`: the value to choose.
For a sign-in that adds a login, it redirects to `/settings.html?login=failed&signin=microsoft-personal#logins` or `...&signin=microsoft-all#logins`.
The page shows it with the sign-in buttons, and at the top of the page for a user who is signed in.
The log holds the code of Microsoft and no token.

| Value | Answer of Microsoft | Value to choose |
|---|---|---|
| `all` | `AADSTS9002346` or `AADSTS9002331` | `personal` |
| `personal` | `AADSTS9002332`, or "not enabled for consumers" | `all` |

Microsoft gives "The client does not exist or is not enabled for consumers" also for a client id that it does not know.
So the text of a page for `wrong-accounts` names both causes: the client id and the choice of accounts.

A save of `personal` by an admin who signed in with a work or school account is a change that ends the login of the caller (see "PUT /api/settings").

### The nginx address (v24)

The nginx address is the only address that the firewall lets in outside setup (D33), and the only one that the host trusts for forwarded headers.
The server files hold it (`ReverseProxy:KnownProxies`), and only root writes them.
So the value that counts is always the server value: `GET` shows `proxyAddress` with `source` `server` and the address that the running host trusts.
The stored row only tells root what was asked for.

A save that gives another address than the one that counts leaves a request for a root action (D121):

| Save | Request | What root does |
|---|---|---|
| `PUT /setup/settings` | `set-proxy` | Changes the firewall rule and the address for good, and restarts the web host |
| `PUT /api/settings` | `try-proxy` | Opens the setup port for 10 minutes (D126), changes the rule and the address, and restarts the web host. It puts the old address back when no `keep-proxy` arrives in those 10 minutes, also after a reboot |

`PUT /api/settings` refuses a new address with 400 `invalid-setting` while no public address is known (no `https` value after the change), because no public check could then pass through it.
It refuses a new address with 400 `invalid-setting` and stores nothing while it cannot read the addresses of the server, and so does `PUT /setup/settings`.

Root reads the stored value through the web host's own command, checks it again (one private IPv4 address, not an address of the server) and changes nothing when it is refused.

The web host leaves `keep-proxy` when a public check that an admin started with `POST /api/settings/public-check` answers `ok` through the address on trial.
Root then keeps the new address and closes the setup port that it opened.

An export holds the stored row, but an import never changes the nginx address of the new server.

### GET /api/settings (v15)

The answer holds every name of the table except `instanceOwner`, and `Cache-Control: no-store`.
It never holds a secret.

```json
{ "settings": {
    "claude.token":  { "source": "stored", "isSet": true, "last4": "9f3a", "updatedAt": "2026-12-23T12:00:00.000Z" },
    "publicAddress": { "source": "server", "isSet": true, "value": "https://squirrel.example.com" },
    "media.enabled": { "source": "server", "isSet": true },
    "speech.key":    { "source": "server", "isSet": null } } }
```

| Field | Meaning |
|---|---|
| `source` | `stored`: a stored value counts. `server`: no stored value counts, so the server value does. |
| `isSet` | Whether there is a value. With `server`, the web host cannot read the files of the worker, so for `claude.token`, `media.enabled`, `speech.endpoint` and `speech.key` it is what the worker reports with its heartbeat (docs/pipeline-contract.md "Worker heartbeat"): `true`, `false`, or `null` (unknown) when there is no heartbeat of at most 2 minutes old, or it does not say. The heartbeat does not say `media.screen`, so with `server` it is always `null`. |
| `value` | Only for a name that is not secret, when `isSet` is true: a string, or a boolean for `media.enabled` and `media.screen`. Absent when the worker reports `isSet`: it never sends a value. |
| `effective` **(v36)** | Only for `media.enabled` with `source` `server`: `true` when the worker runs with media on (also while its speech model is not there yet), `false` when it runs with media off. It is the media state of the heartbeat (docs/pipeline-contract.md "Worker heartbeat"). Absent when there is no heartbeat of at most 2 minutes old, or it has no media state. The value is not a secret; a secret never has this field. |
| `last4` | Only for a stored secret of at least 12 characters: its last 4 characters. |
| `updatedAt` | Only with `stored`: when the value was saved, in the timestamp format of `capturedAt`. |

| Status | When | Body |
|---|---|---|
| 200 | The caller is an admin | the shape above |
| 401 | Not logged in | none (no redirect) |
| 403 | No access, or not an admin | none |

**(v24)** The answer also has `proxyChange`: `null` when the address was never on trial, else the last trial that root wrote.

```json
"proxyChange": { "state": "pending", "address": "10.0.0.12", "previous": "10.0.0.5", "until": "2026-12-27T12:10:00Z" }
```

`state` is `pending`, `kept` or `reverted`.

**(v31)** The answer also has `backfill`: `{ "left": 120 }` while older items wait for a new version of a step (docs/pipeline-contract.md "Backfill"), with `left` the number of these items of all users.
It is `null` when none wait, when there is no heartbeat of at most 2 minutes old, or when the worker did not count them.
The settings page then shows no line; else it shows "Older links get the new version: 120 left".

**(v34)** `backfill` also has `wait`: `null`, or `{ "for": "limit", "until": "2027-01-01T02:00:00.000Z" }` while the backfill waits for the usage limit of Claude, or `{ "for": "login", "until": null }` while it waits for a login that works (docs/pipeline-contract.md "Backfill").
With a wait, the page shows one of these lines instead, with the time in the time zone of the browser: "Older links wait for Claude until 1 January, 3:00" or "Older links wait for Claude to log in again".

**(v33)** The answer also has `oneDriveClientId`: the client id of the Microsoft app for OneDrive (`OneDrive:ClientId`), or `null` when the server has none.
It is not a secret.
The Settings page uses it: the app of OneDrive takes personal accounts only, so a sign-in with that client id gets `microsoft.accounts` `personal`, without a question.

### PUT /api/settings (v15)

Body: `{ "settings": { "<name>": <value or null>, ... } }` with only the names to change.
A value replaces the stored value.
`null` removes it, so the server value counts again.
The server applies all changes or none.
It does not call Anthropic here, it calls Microsoft or GitHub only for the rule below, and it writes the names, never the values, to the log.

The server refuses a change that would leave no working login.
A login is complete when its client id and client secret both have a value (stored, else server).
When the change alters the client id, the client secret or **(v30)** the value of `microsoft.accounts` that counts for a complete login, the server checks the new pair as `POST /api/settings/check` does, before it stores anything.
When the change removes a login that was complete before, or its new pair is `wrong`, the server also checks the pair of each other complete login, although the change does not alter it.
A login works when it is complete and no check of its pair answered `wrong` or **(v30)** `wrong-accounts`: `unreachable` does not stop a save.
A change that does not alter a login pair needs no check.
After the change at least one login works.
The change also does not end the login that the caller uses, unless another admin uses a login that still works.

The server checks the caller first: 401, then 403 (no access, or not an admin), then the write checks of "Request checks".

| Status | When | Body |
|---|---|---|
| 202 | The changes are stored | `{ "restarting": true }`, and **(v24)** `"proxyTrial": true` when it left `try-proxy` |
| 400 | The body is not a JSON object, or `settings` is missing, not an object or empty | `{ "error": "invalid-body", "message": "<text>" }` |
| 400 | A name is unknown, a value fails its check, or only one of the speech pair would be stored | `{ "error": "invalid-setting", "name": "<name>", "message": "<text>" }` |
| 401 | Not logged in | none |
| 403 | No access, or not an admin; or the request is from another site | none; or `forbidden-origin` |
| 409 | The change would leave no working login | `{ "error": "no-login-left", "message": "<text>" }` |
| 503 | The key file is missing or not usable. Nothing is stored. | `{ "error": "no-settings-key", "message": "<text>" }` |
| 503 | **(v24)** A new `proxyAddress` was given, but the server cannot leave the request for root. The changes are stored, the nginx address does not change. | `{ "error": "no-proxy-request", "message": "<text>" }` |

```
PUT /api/settings { "settings": { "claude.token": "sk-ant-…", "github.clientSecret": null } }
202 { "restarting": true }
```

### POST /api/settings/public-check (v24)

No body.
For an admin, with the checks of "Request checks".
It starts the public check of "POST /setup/public-check" while setup is closed too: 200 `{ "url": "…/setup/public-check/<nonce>" }`, or 409 `no-public-address`.
The Settings page requests the path of that address on its own origin, so the request passes through nginx.

### POST /api/settings/check (v15)

Checks values before the admin saves them.
It stores nothing.
The body and the 400, 401 and 403 rows are the ones of `PUT`, without the rule for the speech pair.
A name that is not in the body has its current value (stored, else server); `null` means the server value.

Response 200: `{ "checks": { "github": "valid" } }`, one entry for each of these that the body names:

| Entry | How it is checked |
|---|---|
| `github`, `microsoft` | The server asks the provider with the client id and secret and a dummy code. **(v30)** For Microsoft it asks at the address of `microsoft.accounts`, also when the body names only `microsoft.accounts`. No entry when the id or the secret has no value. |
| `claude` | Only the format of the token. No entry for `null`. |

**(v33)** When the provider says which value is wrong, the answer also has `wrongFields`, with `clientId` or `clientSecret` for that entry: `{ "checks": { "github": "wrong" }, "wrongFields": { "github": "clientSecret" } }`.
GitHub answers 404 for an unknown client id and `incorrect_client_credentials` for a wrong secret.
Microsoft gives `AADSTS700016` for an unknown client id, and `AADSTS7000215` or `AADSTS7000222` for a wrong or expired secret.
Else the field is absent.

Each entry is `valid`, `wrong`, **(v30)** `wrong-accounts` (only `microsoft`: the value of `microsoft.accounts` does not match the app) or `unreachable`.
`unreachable` (the provider gives no usable answer) is a warning: it does not stop a save.

## Setup (self-hosted host only)

**(v16)** An operator sets up a new server in the browser on the local network.
The Functions host maps none of the routes in this section (D47).

### When setup is open

A setup key opens setup (DESIGN.md D124).
The installer makes the first one, and `squirrel-setup` on the server makes a new one.
Setup is open when a key was made, and there is no active admin (see "Who has access") or `squirrel-setup` opened setup again.
When the host cannot read the setup state, setup is closed.

A server with an active admin on which nobody ran `squirrel-setup` never has setup open.

While setup is open and there is no active admin:

- Every `/api/*` request from the local network (see below) answers 503 `setup-not-finished`, before the caller check.
  Every other `/api/*` request gets the same answer as while setup is closed.
- A direct request from the local network for `/` answers 302 to `/setup`.

A server that has an active admin keeps serving `/` and `/api/*` as before while setup is open again.

### Who can reach the routes

A request is **from the local network** when all of these hold (D125):

- The peer address of the connection is private or link-local.
- The peer is not the nginx address (a trusted proxy).
- It has no `Forwarded`, `X-Forwarded-*` or `X-Real-IP` header.
- Its host is one of the server's own IP addresses, not a name.

The host reads these addresses on each such request.
A read that fails because the network interfaces change is tried again at most 2 times; when each read fails, the request is not from the local network.

The host checks the peer as it is, before it applies forwarded headers.

The firewall is narrower than this definition: it lets only the IPv4 subnet of the container reach the app port (D126).
**(v24)** Outside setup, only the nginx address reaches it; without an nginx address, nothing does.
A client on another private subnet, or with IPv6 only, cannot connect.

| Route | Who can reach it |
|---|---|
| `GET /setup` | The local network |
| `POST /setup/unlock` | The local network |
| `GET /setup/state` | The local network, with a setup session |
| `PUT /setup/settings` | The local network, with a setup session |
| `POST /setup/check` | The local network, with a setup session |
| `POST /setup/public-check` | The local network, with a setup session |
| `GET /setup/public-check/{nonce}` | Anyone who has an unused nonce, also through nginx. No session |
| `POST /setup/apply` | The local network, with a setup session |
| `POST /setup/claim` | The local network, with a setup session |
| `PUT /setup/import/file`, `POST /setup/import` | The local network, with a setup session, on a server without an active admin |
| `GET /setup/import` | The local network, with a setup session on a server without an active admin, or with the import cookie |
| `GET /.auth/login/{provider}?setup=<ticket>` | Anyone, also through nginx. Only an unused ticket gives more than a normal sign-in |

For the routes under `/setup`, the host checks in this order:

1. Setup is open and the caller can reach the route.
   Else 404, the same answer as for a path that does not exist.
   This also holds for `/setup.html` and every other path under `/setup/`, for a host name that `AllowedHosts` does not list, and on a host that cannot run setup.
2. The setup session, where the table asks for one.
   Else 401 without a body.
3. For POST and PUT, the checks of "Request checks": 403 `forbidden-origin`, 415, 413.
4. The rules of the route.

These checks do not apply to `GET /.auth/login/{provider}`.
That route never answers 404 or 401 because of setup: it ignores an invalid ticket, and every ticket while setup is closed, and does a normal sign-in.

So every `/setup` route below can also answer 404, a route with a session can answer 401, and a POST or PUT can answer 403, 415 or 413.
The scripts of the page (`setup.js`, `lib/setup.js`) are static files like the other scripts and hold no secret.

The host never writes the key, the session cookie, a nonce, a ticket or a secret value to a log.
Every answer under `/setup` has `Cache-Control: no-store`.

### GET /setup

200: the setup page (HTML).

**The link with the key.**
`squirrel-setup` prints `http://<address>:<port>/setup#key=<key>`.
The key is in the fragment: a browser does not send a fragment, so the key is in no log of the server or a proxy and in no `Referer`.

- The page reads `key` from the fragment only, never from the query.
  It removes the fragment from the address bar and from the history entry (`history.replaceState`) before it makes a request.
- With a key and no setup session, the page calls `POST /setup/unlock` as the key form does, and on 200 opens the first step that is not done.
  On every other answer it shows the key form with the same text as for a typed key.
  An empty `key` makes no call.
- With a setup session, the page does not call `unlock`: it goes on where it was.
- A page that is open already does the same when its fragment changes (`hashchange`).

The rules of the key are those of a typed key (below).
A link counts as one try.

### POST /setup/unlock

Body: `{ "key": "<text>" }`.
Spaces around the key and the case of its letters do not matter.

| Status | When | Body |
|---|---|---|
| 200 | The key is right. It is now used up: the same key is wrong from then on. | none, and the session cookie |
| 400 | The key is wrong or used | `{ "error": "wrong-key", "message": "<text>" }` |
| 400 | The body is not a JSON object with a text `key` | `{ "error": "invalid-body", "message": "<text>" }` |
| 410 | The key is right but older than 24 hours | `{ "error": "expired-key", "message": "<text>" }` |
| 429 | The address is locked | `{ "error": "locked", "message": "<text>" }` and `Retry-After` in seconds |

Five wrong keys from one address lock that address for 15 minutes.
While it is locked, every unlock from it answers 429, also with the right key.
The count is in memory.

The session cookie is `HttpOnly`, `SameSite=Strict` and has the path `/setup`.
It is not `Secure`, because the local network has no HTTPS (D128).
It is valid for 1 hour, and it survives a restart of the host.
A new key ends every older session.

### GET /setup/state

200:

```json
{ "settings": { "publicAddress": { "source": "stored", "isSet": true, "value": "https://squirrel.example.com", "updatedAt": "2026-12-23T12:00:00.000Z" } },
  "publicCheck": { "result": "no-https", "detail": "proxy_set_header X-Forwarded-Proto $scheme;" } }
```

`settings` has the shape and the rules of `GET /api/settings`, so it holds no secret.
`publicCheck` is `null` until the first `POST /setup/public-check`, then the last check.
The host keeps it in memory, so it is `null` again after a restart:

| `result` | Meaning | `detail` |
|---|---|---|
| `pending` | No request arrived yet | `null` |
| `expired` | No request arrived in 2 minutes | `null` |
| `wrong-proxy` | The request did not come from the nginx address | **(v24)** the address that was seen when it is a private IPv4 address, else `null`. The page offers to use it as `proxyAddress` |
| `no-https` | No `X-Forwarded-Proto: https` | the nginx line that is missing |
| `wrong-host` | The host name is not the one of `publicAddress` | the host name that was seen |
| `ok` | Address, HTTPS and host name are right | `null` |

When more than one thing is wrong, `result` is the first one in the order of the table.

### PUT /setup/settings

The body, the names and the checks of `PUT /api/settings`, with the same code.
Differences: the web host does not restart (`POST /setup/apply` does that; the worker restarts as after every write), and it does not ask for a working login, so the steps can be saved one at a time.

| Status | When | Body |
|---|---|---|
| 200 | The changes are stored | `{ "restarting": false }`, or **(v24)** `{ "restarting": true }` when it left `set-proxy`: the page then waits until `GET /setup/state` shows the new address |
| 400 | As for `PUT /api/settings` | `invalid-body` or `invalid-setting` |
| 503 | The key file is missing or not usable. Nothing is stored. | `{ "error": "no-settings-key", "message": "<text>" }` |
| 503 | **(v24)** A new `proxyAddress` was given, but the server cannot leave the request for root. The changes are stored, the nginx address does not change. | `{ "error": "no-proxy-request", "message": "<text>" }` |

### POST /setup/check

The body, the answers and the 200 and 400 rows of `POST /api/settings/check`, with the same code.

The setup page calls it before it saves the step Sign-in.
On a `wrong` entry it says so at the field and saves only when the operator chooses to go on.
`unreachable` does not stop the step.
A check that fails itself (for example a 500, a 504 of the proxy or no answer) does not stop it either: the page goes on to the save.
A 400 or an ended session stops it.

### POST /setup/public-check and GET /setup/public-check/{nonce}

The server cannot call its own public address, so the browser does.
`POST` has no body.
The page opens the address from the answer in a new tab, and reads the result from `GET /setup/state`.

| Status of `POST` | When | Body |
|---|---|---|
| 200 | A new check started. It replaces an older one. | `{ "url": "https://<publicAddress>/setup/public-check/<nonce>" }` |
| 409 | `publicAddress` has no value | `{ "error": "no-public-address", "message": "<text>" }` |

`GET /setup/public-check/{nonce}` works once, for 2 minutes.
A nonce of `POST /setup/public-check` works only while setup is open; **(v24)** a nonce of `POST /api/settings/public-check` also while it is closed.
It accepts any peer and any host name, and it records the result.

| Status of `GET` | When | Body |
|---|---|---|
| 200 | The nonce is unused and not expired | a short HTML page: go back to the setup page |
| 404 | Any other nonce, also a second request with the same one | none |

### POST /setup/apply

No body.
The host restarts with the stored settings (D120).
The session stays valid.

| Status | When | Body |
|---|---|---|
| 202 | The restart starts | `{ "restarting": true }` |
| 409 | No login is complete (see `PUT /api/settings`) | `{ "error": "no-login", "message": "<text>" }` |

### POST /setup/claim

Body: `{ "provider": "aad" | "github" }`.
Gives the address at which the operator signs in to become the admin.

| Status | When | Body |
|---|---|---|
| 200 | | `{ "url": "https://<publicAddress>/.auth/login/<provider>?setup=<ticket>" }` |
| 400 | The body is not a JSON object with a known `provider` | `{ "error": "invalid-body", "message": "<text>" }` |
| 409 | The login of this provider is not enabled on the running host, or `publicAddress` has no value | `{ "error": "no-login", "message": "<text>" }` |

A ticket works once, for 10 minutes, and only while setup is open with the same key.
The host carries it through the login in the protected login state, not in a cookie.

A sign-in with a valid ticket ends setup (below).
A sign-in with a used, expired or older ticket, or without one, is a normal sign-in: it gives no role and no access that the user did not have.
Two sign-ins with one ticket make one admin.

### The end of setup and opening it again

**End.**
The first sign-in with a valid ticket does three things in one transaction: it uses up the ticket, it makes the user an active admin, and it completes setup.
It uses up the ticket also for later: every ticket and setup session of that key ends, so none of them works when the server has no active admin again.
It also stores `instanceOwner` when none is set, and it asks for the root action `close-setup` (D121), which closes the firewall (D126).
The web host applies the stored `instanceOwner` at once and does not restart for it, so the app stays usable right after the sign-in; when another settings change is also not yet applied, it restarts as for any change (D120).
The worker restarts between jobs.
From then on every `/setup` route answers 404.

**Without a sign-in.**
The firewall closes 24 hours after `squirrel-setup` opened it.
The setup page can then no longer be reached directly from the local network.
Run `squirrel-setup` again.

**Open again.**
`squirrel-setup` on the server makes a new key, opens the firewall and prints the link with the key (see "GET /setup") and the key.
On a server with an admin it asks for a confirmation first; **(v24)** `squirrel-setup --reopen` does not ask, for `pct exec`.
This is the way back in when no admin can sign in.
A new key ends all older sessions and tickets.
The sign-in with a ticket adds or activates an admin; other users and `instanceOwner` stay as they are.

## Endpoints

All endpoints are under `/api` on the app origin.
The same origin serves the PWA.
Every endpoint applies "Authentication and authorization" above.

Every 400 and 404 body has the shape `{ "error": "<code>", "message": "<text>" }`.
Clients act on `error`.
`message` is for people.

### POST /api/captures

Request body (JSON):

| Field | Type | Required | Notes |
|---|---|---|---|
| `schemaVersion` | int | yes | **(v2)** `1` or `2`. |
| `id` | string (UUID) | yes | Generated by the client. It is the item id, so a retry cannot create a duplicate. |
| `url` | string or null | no | Android usually leaves this empty. |
| `title` | string or null | no | As shared. The server resolves the URL first, then truncates it to 1000 characters. |
| `text` | string or null | no | As shared. On Android the URL is usually here. The server resolves the URL first, then truncates it to 20000 characters. |
| `note` | string or null | no | The user's note. Max 2000 characters. |
| `capturedAt` | string (ISO 8601, UTC) | yes | When the user shared the item. |
| `client` | string | yes | Client id and version, for example `pwa/1` or `extension/1`. |
| `tags` | array of strings, or null | no | **(v2)** Only in `schemaVersion` 2. Absent or `null` means no tags. The server normalizes the list (see "Tags"). In a `schemaVersion` 1 body the server ignores `tags`. |
| `queue` | boolean, or null | no | **(v10)** Put the new item in the caller's reading queue. Absent or `null` means `true`, in `schemaVersion` 1 and 2 bodies. Another type is 400 `invalid-body`. The Azure host ignores it (D47). |

The server removes every NUL character (U+0000) from `url`, `title`, `text`, `note` and `client` before it applies the rules below (SEC-8).
PostgreSQL cannot store NUL in text, and a client must not retry a body forever.

**(v2)** Shares that a phone queued offline before the upgrade are v1 bodies (D43).
The server must accept them for as long as such shares can exist.
A v1 body stores an item with `tags` `[]`.

URL resolution (server and client use the same rule):
1. Use `url` if it is an absolute `http` or `https` URL.
2. Else use the first `http`/`https` URL found in `text`.
3. Else use the first `http`/`https` URL found in `title`.
4. Else reject with 400.

A URL in free text starts at `http://` or `https://` and ends at the first whitespace.
Then strip trailing characters `.,;:!?'"` and an unbalanced trailing `)` or `]`.
Repeat until nothing changes.
Match the scheme case-insensitively.
Skip a candidate that does not parse as an absolute URL, and use the next one.
The server stores its own normalized form (.NET `Uri.AbsoluteUri`).
The server's URL is the stored value.
The client resolves the URL only for display.

Responses:

| Status | When | Body |
|---|---|---|
| 201 | New item stored and queued | `{ "id": "...", "status": "captured" }` |
| 200 | **(v8)** An item with this `id` already exists for the caller | `{ "id": "...", "status": "<current status>" }` |
| 400 | Invalid body, or no URL can be resolved | `{ "error": "<code>", "message": "<text>" }` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |
| 409 | **(v8)** An item with this `id` exists and its owner is another user. Final for this id: do not resend it; drop the entry or use a new `id` (see "POST /api/captures: 409 id-taken") | `{ "error": "id-taken", "message": "<text>" }` |

Error codes for 400: `invalid-body`, `unsupported-schema-version`, `invalid-id`, `invalid-captured-at`, `invalid-client`, `note-too-long`, `no-url`, **(v2)** `invalid-tags`.
The server stores `capturedAt` as fixed-width UTC (`yyyy-MM-ddTHH:mm:ss.fffZ`), so string order is time order.
It accepts any ISO 8601 offset.

**(v2)** On 200 (the item exists) the server changes nothing.
It ignores the `tags` and `note` of the retry.
Use PATCH to change an existing item.

**(v10)** When the server cannot write the queue entry of a new item, it logs the error and still answers 201.
A retry repairs this: on 200, unless its body has `"queue": false`, the server adds an unread entry when the caller has none for the item.
It never changes an existing entry, so a done entry stays done.
`POST /api/captures/{id}/queue` also adds the item.

The SWA route rule can answer 401 before the Function runs, also for a logged-in user without the role.
Clients treat 401 and 403 the same: keep the item pending and ask the user to log in with the right account.

### Tags (v2)

A tag is a short normalized string.
Tags are flat: there are no categories and no tag table.
The set of tags is the union of the `tags` of all items.

The server is the authority.
It normalizes every tag it receives (POST, PATCH and the `tag` query parameter) and stores only normalized tags.
Clients apply the same rules to show a chip before sync.
After sync, the server value wins.

#### Normalize one tag

Apply these steps in order:

1. Lowercase.
   Server: .NET `ToLowerInvariant()` (simple case mapping).
   JavaScript: `toLowerCase()`.
2. Convert to Unicode NFC.
3. Replace every character that is not allowed with a space.
   Allowed characters: Unicode letters (categories `L*`), combining marks (`Mn`, `Mc`), decimal digits (`Nd`), and the four characters `-` `.` `+` `#`.
   So whitespace, `_`, `/`, `,`, `'`, emoji and all other punctuation become a space.
4. Trim spaces at both ends.
   Remove all `#` characters at the start.
   Trim spaces at both ends again.
5. Replace each run of spaces and `-` characters with one `-`.
   Remove `-` at the start and at the end.
6. If the result has more than 40 Unicode code points, keep the first 40 code points, then remove `-` at the end.
   Count code points, not UTF-16 units (.NET `EnumerateRunes()`, JavaScript `Array.from()`).
7. If the result is empty, drop the tag.

Examples:

| Input | Result |
|---|---|
| `  #Machine Learning ` | `machine-learning` |
| `AI/ML` | `ai-ml` |
| `rock_n_roll` | `rock-n-roll` |
| `C++`, `.NET`, `c#` | `c++`, `.net`, `c#` |
| `Café`, `日本語` | `café`, `日本語` |
| `###`, `🔥`, `   ` | dropped |

There is no stemming: `news` and `new` stay different tags.
Lowercasing can differ between .NET and JavaScript for a few characters (for example `İ`).
That is acceptable, because the server value wins.

#### Normalize a tag list

1. Normalize each element in order.
   Drop empty results.
2. Remove duplicates (exact ordinal match).
   Keep the first one.
3. Keep the first 10 tags.
   Drop the rest.

The stored order is the order after these steps.

#### Rejected or dropped

The server never rejects a capture because of the content of a tag.
A tag that normalizes to empty is dropped.
Tags after the tenth are dropped.
A long tag is cut.
This keeps "never lose a capture" (D11).
Clients stop the user at 10 tags and show the normalized form, so dropping is rare.

The server answers 400 `invalid-tags` only for a malformed `tags` value:

- `tags` is not an array (and not `null`, in POST).
- An element is not a string.
- The array has more than 50 elements.

### GET /api/captures

Query parameters, all optional: **(v39)** `view` and `via` (see "The overview (v39)"), **(v4)** `status` and `sourceType` (each can repeat, see below), `continuationToken`, `pageSize` (default 50, max 100), **(v2)** `q`, `tag`, `untagged`, `archived`.

**(v2)** New filter parameters:

| Parameter | Values | Meaning |
|---|---|---|
| `q` | text, max 200 characters | Text search. See below. Empty or only whitespace means no search. |

**(v2)** An empty value (`q=`, `untagged=`, `archived=`, `status=`) counts as absent.
An empty `tag=` is `invalid-filter`, because a tag value must normalize to a non-empty tag.
| `tag` | a tag; repeat for more (`?tag=a&tag=b`), max 10 | The item has **all** given tags (AND). The server normalizes each value first. |
| `untagged` | `true` or `false` | `true`: only items with no tags. `false` or absent: no filter. |
| `archived` | `false`, `true` or `all` | `false` (default): only items with `archivedAt` null. `true`: only archived items. `all`: both. |

Search with `q`:

1. Split `q` on whitespace into terms.
2. An item matches when every term is a substring of at least one of `note`, `title`, `displayTitle`, `url`, `summary` or one of its `tags`.
   Different terms can match different fields.
3. The match is case-insensitive.
   It does not ignore accents: `e` does not match `é`.
4. All characters are literal.
   `%`, `_` and `*` are not wildcards.

The search does not cover `text`.
Use `tag` to filter on exact tags.

**(v4)** `status` and `sourceType` can repeat (`?status=failed&status=blocked-auth`).
The values of one parameter combine with OR: the item has any of the given values.
At most 10 values per parameter, else 400 `invalid-filter`.
An empty value (`status=`) counts as absent.

All parameters combine with AND: `status`, `sourceType`, `q`, `tag`, `untagged` and `archived`.
So `?status=failed&status=blocked-auth&sourceType=web` means (failed OR blocked-auth) AND web.

Response 200:

```json
{ "items": [ CaptureListItem, ... ], "continuationToken": "..." | null }
```

**(v3)** Each item is a `CaptureListItem`: the `CaptureItem` fields without `text`, `steps` and **(v17)** `related`.
Use `GET /api/captures/{id}` for those.

Items are sorted by `capturedAt`, newest first.
`pageSize` above 100 is capped at 100, however large (also above the 32-bit integer range).
`continuationToken` is opaque.
Send back only a value from an earlier response with the same filter parameters (`status`, `sourceType`, **(v2)** `q`, `tag`, `untagged`, `archived`).
A token the store cannot read gets 400 `invalid-continuation-token`, never a 500.
On the self-hosted stores (in-memory and Postgres), a token belongs to the filter set it came from: `pageSize` is not a filter, so one token works with any page size, but a different `status`, `sourceType`, `q`, `tag`, `untagged` or `archived` invalidates it, with the same 400.
On Azure (D47) the token is the Cosmos service's native continuation token and is not bound to a filter set: the result of a token from a different filter set is undefined.
A page can hold fewer than `pageSize` items, also when `continuationToken` is not null.
A null `continuationToken` means there are no more items.

| Status | When | Body |
|---|---|---|
| 200 | Always, unless a row below applies | the list above |
| 400 | `pageSize` is not a positive whole number (digits only, at least 1) | `{ "error": "invalid-page-size", "message": "<text>" }` |
| 400 | `continuationToken` is malformed, or (self-hosted stores) was not returned by an earlier response for the same filters | `{ "error": "invalid-continuation-token", "message": "<text>" }` |
| 400 | **(v2)** A filter value is not valid (list below) | `{ "error": "invalid-filter", "message": "<text that names the parameter>" }` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |

**(v2)** `invalid-filter` cases: `q` longer than 200 characters; more than 10 `tag` values; a `tag` value that normalizes to empty; `untagged` not `true` or `false`; `archived` not `false`, `true` or `all`; `untagged=true` together with `tag`.

Error codes for 400: `invalid-page-size`, `invalid-continuation-token`, **(v2)** `invalid-filter`.

### GET /api/captures/counts (v4)

**(v4)** Counts for the filter pane of a client (D64).
It takes the same filter parameters as `GET /api/captures` (`status`, `sourceType`, `q`, `tag`, `untagged`, `archived`) with the same values, limits and rules.
It takes no `pageSize` and no `continuationToken`.
It has the same errors (400 `invalid-filter`, 401, 403) and the same access rule as the list.

Response 200:

```json
{ "total": 12, "status": { "captured": 3, "failed": 1 }, "sourceType": { "web": 9, "github": 3 } }
```

- `total`: the number of items that match every filter.
  It equals the number of items the list returns over all pages.
- `status`: per status value, the number of items that match every filter **except** `status` (facet counts).
- `sourceType`: per source type, the number of items that match every filter **except** `sourceType`.
- A value with count 0 is absent.
  A client shows 0 for the values it knows.

### PATCH /api/captures/{id} (v2)

Changes the user's fields of one item: `note`, `tags` and the archived state.

`{id}` is the item id.
It matches the stored id exactly (ordinal, case-sensitive).

Request body (JSON object).
Every field is optional.
An absent field stays unchanged.

| Field | Type | Meaning |
|---|---|---|
| `note` | string or null | Replaces the note. `null` clears it. Max 2000 characters. The server removes every NUL character (U+0000) first. |
| `tags` | array of strings | Replaces the whole tag list. The server normalizes it (see "Tags"). `[]` removes all tags. `null` is not valid. |
| `archived` | boolean | `true`: archive. Sets `archivedAt` to the server time, or keeps the existing `archivedAt` if the item is already archived. `false`: unarchive. Sets `archivedAt` to `null`. |

The server ignores unknown fields.
It also ignores fields that only the server or pipeline sets (`url`, `status`, `summary`, `progress` and the rest).

**(v3)** `progress` on an item is the step the runner works on now (D61): `{ "step": "summarise", "index": 3, "total": 4 }`.
`index` starts at 1.
`total` is the number of steps in the plan of this run (a `fromStep` run counts the whole plan, so `fromStep: summarise` starts at index 3 of 4).
`null` when no run is active, and on hosts with no pipeline (Azure, D47).
The worker sets `progress`; PATCH ignores it.
A string with a lone surrogate escape (for example `"x\ud83d"`) is 400 `invalid-body`.

Rules:

- **Concurrency: last write wins, in arrival order.**
  The server applies each PATCH when it arrives.
  It does not compare versions, and it ignores `If-Match` and `If-Unmodified-Since`.
  For one user this is enough.
  Because PATCH changes only the fields it sends, an old offline edit overwrites only those fields.
- If at least one stored value changes, the server sets `updatedAt` to the server time.
  If nothing changes, `updatedAt` stays the same.
  So a repeated PATCH is idempotent.
- PATCH works in every `status`.
  It does not enqueue the item and does not change `status`, `summary` or `steps`.
- **(v10)** `"archived": true` also marks the caller's reading queue entry done (see "Queue membership").

Responses:

| Status | When | Body |
|---|---|---|
| 200 | The item exists. The change is applied (or nothing changed). | **(v3)** The `CaptureListItem` after the change (no `text`, no `steps`) |
| 400 | The body is not valid (codes below) | `{ "error": "<code>", "message": "<text>" }` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |
| 404 | No item with this id | `{ "error": "not-found", "message": "<text>" }` |

Error codes for 400: `invalid-body` (not a JSON object, `note` not a string or `null`, `archived` not a boolean), `note-too-long`, `invalid-tags`.
The server validates the body before it looks up the item.
So an invalid body gives 400, also for an unknown id.

### GET /api/captures/{id} (v3)

Returns one item with its pipeline details.

`{id}` is the item id.
It matches the stored id exactly (ordinal, case-sensitive).

Response 200: the full `CaptureItem` (with `text`).
`steps` holds the **latest** result per `step` name, in the order of the latest results (oldest first).
The server keeps the full history of step results; this endpoint shows only the latest one per step.
On the Azure host (capture-only, D47) `steps` is always `[]`.

| Status | When | Body |
|---|---|---|
| 200 | The item exists | the `CaptureItem` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |
| 404 | No item with this id | `{ "error": "not-found", "message": "<text>" }` |

### DELETE /api/captures/{id} (v2)

Deletes one item for good (hard delete).
There is no undo and no trash.
The client asks the user to confirm.

The server deletes the item and all data stored for it: step results, and large text in Blob Storage on Azure.

Queued jobs for the item stay in the queue.
The worker drops them without work, and never creates the item again (`docs/pipeline-contract.md`, "Worker rules").

The server keeps no record of deleted ids.
A later POST with the same `id` creates the item again (201).

Responses:

| Status | When | Body |
|---|---|---|
| 204 | The item existed and is deleted | none |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |
| 404 | No item with this id (also a second DELETE) | `{ "error": "not-found", "message": "<text>" }` |

A client that queued a DELETE treats 404 as done.

### POST /api/captures/{id}/reprocess (v2, pipeline)

Queues the item for the pipeline again (DESIGN.md D2, D19).
The worker runs the steps again, also for an item with a final status.

`{id}` is the item id.
It matches the stored id exactly (ordinal, case-sensitive).

Request body: empty, or a JSON object.
Every field is optional.
The server ignores unknown fields.

| Field | Type | Meaning |
|---|---|---|
| `fromStep` | string | `fetch` (default): run every step. **(v3)** `extract`: keep the stored fetched page and run from the extract step. `summarise`: keep the stored extracted text and run only the summary and the links. `links` (D59): keep the stored extracted text and run only the GitHub link lookup. `distil` (D83): keep the stored summary and text and run the knowledge steps from `distil` on, in the worker lane `knowledge`. **(v7)** `follow` (D90): the same from the link follow on. `confirm` (D92): the same from the entity lookup on. **(v23)** `learnings` (D928): only the learnings of the item. When the stored data for that step is missing, the worker runs every step. |

Rules:

- The server does not change the item.
  It queues a reprocess job with the `fromStep` of the body (`docs/pipeline-contract.md`, "Queue message").
- The worker sets `status` when it starts.
  Until then, `status` stays as it is.
- A second call queues a second job.
  The worker runs both.

Responses:

| Status | When | Body |
|---|---|---|
| 202 | The item exists and the job is queued | `{ "id": "...", "status": "<current status>" }` |
| 400 | The body is not valid (codes below) | `{ "error": "<code>", "message": "<text>" }` |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |
| 404 | No item with this id | `{ "error": "not-found", "message": "<text>" }` |

Error codes for 400: `invalid-body` (not empty and not a JSON object, or `fromStep` not a string), `invalid-from-step` (`fromStep` not `fetch`, `extract`, `summarise`, `links`, `follow`, `distil`, `confirm` or, **(v23)**, `learnings`).
The server validates the body before it looks up the item.

### GET /api/tags (v2)

Returns every tag in use, with counts.
It takes no query parameters.
The server ignores unknown parameters.

Response 200:

```json
{
  "tags": [
    {
      "tag": "rust",
      "count": 12,
      "lastUsedAt": "2026-11-28T19:02:11.000Z",
      "hosts": [ { "host": "github.com", "count": 7 }, { "host": "youtube.com", "count": 2 } ]
    }
  ]
}
```

| Field | Meaning |
|---|---|
| `tag` | A normalized tag. |
| `count` | The number of items that have the tag. Archived items count too. |
| `lastUsedAt` | The latest `updatedAt` of the items that have the tag. Same fixed-width UTC format as `capturedAt`. |
| `hosts` | Per-host counts for this tag: the number of items with the tag, per host of the item URL. Sorted by `count` descending, then `host` ascending (ordinal). |

- The list holds only tags with `count` at least 1.
  There is no paging.
- Sort order: `count` descending, then `tag` ascending (ordinal).
- Archived items count, because the goal is to reuse the existing vocabulary.
  Archiving means "done", not "wrong tag".
- `lastUsedAt` is approximate: any change to an item's note, tags or archived state moves its `updatedAt`.

Host of an item: the host of its stored `url`, in ASCII form (punycode, .NET `Uri.IdnHost`, JavaScript `new URL(u).hostname`), lowercase, without the port, with one leading `www.` removed.
`https://www.GitHub.com:443/x` has host `github.com`.

The server sends the per-host data in this one response, so that same-site suggestions work offline.
There is no `GET /api/tags?host=…`.

How clients compute suggestions from the cached response:

| Group | Rule |
|---|---|
| Same site | Compute the host of the capture URL with the rule above. Take the tags whose `hosts` contains that host. Sort by that host's `count` descending, then `lastUsedAt` descending. |
| Recent | Sort all tags by `lastUsedAt` descending. |
| Frequent | Sort all tags by `count` descending (the response order). |

Show the groups in the order same site, recent, frequent.
Skip a tag that an earlier group shows, and a tag that is already on the item.
The number of chips per group is a client choice (about 5).

Responses:

| Status | When | Body |
|---|---|---|
| 200 | Always, unless a row below applies | the list above |
| 401 | Not logged in | none (no redirect) |
| 403 | Logged in, but not on the allow-list | none |

Rename and merge of tags are not in v2.

## Live updates (self-hosted host only)

`GET /api/live` upgrades to a WebSocket that pushes the progress of running items and the arrival of new captures.
The Azure host has no `/api/live` (DESIGN.md D47).

- **Handshake.**
  The same caller check as `/api`: 401 (not logged in) or 403 (not on the allow-list).
  The `Origin` header must be this site, else 403 (cross-site WebSocket hijacking).
  A request without `Origin` is not from a browser and passes.
  The server refuses before the upgrade.
- **Messages** (server to client, JSON text frames).
  The server ignores every client message.

```json
{ "type": "progress", "id": "…", "status": "processing", "progress": { "step": "summarise", "index": 3, "total": 4 } }
{ "type": "settled", "id": "…" }
{ "type": "created", "id": "…" }
{ "type": "ask", "id": "…", "status": "answered" }
{ "type": "research", "id": "…", "status": "ready" }
{ "type": "research-message", "researchId": "…", "id": "…", "status": "answered" }
```

- `progress` is sent when an item is in status `processing` and its `progress` is new or changed.
  `progress` is `null` when the item has none yet.
  The first message after a connect also reports the items that already run.
  A client that connects later learns only of later changes, so it reads `GET /api/captures?status=processing` first.
- `settled` is sent when an id is no longer in status `processing`.
  The client then reads the item with `GET /api/captures/{id}`.
- `created` is sent once for a capture that appears after the host first read the store for this socket (any client: share target, extension, PWA form).
  The host detects it in the shared once-per-second loop: the loop also reads the newest page of items (`capturedAt` order, archived too) and remembers the ids it has seen.
  The first read after the loop starts only fills that set, so an item stored before the connect gets no message.
  **(v8)** The host reads the page with the scope of the socket's caller: `progress`, `settled` and `created` carry only items the caller can see, so a capture by another user sends nothing to this socket.
  An item whose `capturedAt` is older than the whole newest page is not seen.
  The client reads the item with `GET /api/captures/{id}`.
  A client that reconnects reads the first page of `GET /api/captures` again, because it may have missed messages while it was disconnected.
- **(v11)** `ask` reports the status of one of the caller's asks.
  The once-per-second loop reads the newest page of the caller's asks and sends a message when a status is new or changed.
  The newest page holds 50 asks: a status change of an older ask sends no message, and the client reads that ask with `GET /api/asks/{id}`.
  The first read for a socket reports only the asks that are not final (`pending`, `answering`, `waiting-quota`).
  A status that lasts less than a loop can be skipped.
  A client that reconnects reads its open asks again.
- **(v18)** `research` and `research-message` work as `ask` does.
  The loop reads the caller's research, and the newest 50 messages of all of it, and sends a message when a status is new or changed.
  The first read for a socket reports only what is not final: research in `pending`, `running` or `waiting-quota`, messages in `pending`, `answering` or `waiting-quota`.
  A client that reconnects reads its open research again.
- A client that closes the socket gets the server's close frame with close code 1000.
- The host checks the allow-list for each open socket once per second.
  A user who leaves the allow-list gets close code 1008.
- A host that stops (restart, update) closes each open socket with close code 1001 and waits at most 1 second for the client to answer.
  The client reconnects.
- The server sends a WebSocket ping every 30 seconds (the Cloudflare idle limit is 100 seconds).

## CaptureItem (stored, returned by GET /api/captures/{id})

**(v3)** `CaptureListItem` (returned by `GET /api/captures` and `PATCH`) has the same fields without `text`, `steps`, **(v17)** `related`, **(v23)** `learnings` and `creator`, **(v32)** `thing` and **(v42)** `hasText`.
It has `links`, `displayTitle`, `progress`, `tools`, **(v32)** `things`, `foundVia`, `learningCount` and `knownLearnings`.

| Field | Type | Notes |
|---|---|---|
| `id` | string | Client-generated UUID. Also the Cosmos partition key (`/id`). |
| `ownerProvider`, `ownerUserId` | string or null | **(v8)** The owner of the item: the `(provider, userId)` of the user who captured it, set by the server from the caller. **Stored, never returned**: no response carries these two fields. `null` for items stored before v8, until the `owner-backfill` job fills them (DESIGN.md D98). |
| `schemaVersion` | int | **(v2)** The version of the stored item shape. A v2 server writes `2` for every new item, also from a v1 body. Items stored before v2 keep `1`. Clients must not depend on this value. |
| `url` | string | The resolved URL. |
| `title`, `text`, `note` | string or null | As received. `note` can change by PATCH. |
| `sourceType` | string | Derived from the URL host: `github`, `arxiv`, `youtube`, `reddit`, `instagram`, `podcast` (pca.st, pocketcasts.com, podcasts.apple.com), `web` (everything else). |
| `status` | string | v1 values: `captured`, `processing`, `summarised`, `needs-extractor`, `failed`, `blocked-auth`; **(v3)** `processed`, `blocked-quota`. The Capture port writes only `captured`. The worker writes the others (see "Item status"). Clients show an unknown value as text. |
| `capturedAt` | string (ISO 8601) | From the client. |
| `receivedAt` | string (ISO 8601) | Set by the server. |
| `client` | string | From the client. **(v17)** `squirrel/found` for a found item. **(v19)** `research/1` for a kept source. |
| `summary` | string or null | The latest summary text. `null` at capture. The Summarise step sets it. |
| `steps` | array | Empty at capture. Later each entry is `{ step, handler, version, status, startedAt, finishedAt, result, error, runId, configHash }`. See "Step results". Not in `CaptureListItem`. |
| `links` | array or null | **(v3)** Links the worker found for the item (the GitHub lookup, D59). `null` when the lookup did not run. Each entry is `{ url, status, title }`. `status` is `confirmed` (the GitHub API found a repository that the caption names, or that a pair of page keywords names, #348) or `guess` (a repository found only by the name in one page keyword, #924; an old item can also hold a legacy `guess`). `title` is the repository name (`owner/repo`). `url` is a `https://github.com/...` URL. Clients show a `guess` as a guess, never as confirmed. When a tool of the item is `confirmed` (`tools`), clients do not show a `guess` link (#924). The worker sets `links`; PATCH ignores it. **(v38)** The server leaves out an address that the user answered with `no` ("Answer a guess"). |
| `displayTitle` | string or null | **(v3)** The heading a client shows first (D60, D62). The worker sets it at the end of a run; the order of its sources is in `docs/pipeline-contract.md`, "Display title". `null` before processing and on hosts with no pipeline (Azure). `title` keeps its meaning (as shared). Clients show `displayTitle`, else `title`, else `url`. The worker sets `displayTitle`; PATCH ignores it. |
| `tags` | array of strings | **(v2)** Normalized tags, max 10. `[]` when there are none. Never `null`. |
| `archivedAt` | string (ISO 8601) or null | **(v2)** When the user archived the item. `null` when not archived. Separate from `status`, which belongs to the pipeline. |
| `problem` | object or null | **(v5)** Why a problem item stopped: `{ step, message }` (see "What is new in v5"). Read from the step store when the item is returned, never stored. `null` for other items and on hosts with no step store. Only in the responses; PATCH ignores it. |
| `suggestedTags` | array or null | **(v3)** Tags the summary step suggests: `[{ "tag": "rust", "kind": "existing" \| "new" }]`, at most 8. `null` when there are none or the host has no step store (Azure). Only in `CaptureListItem` (the full item has the same data in `steps`). The server validated every tag; a client never applies one without a tap (the worker does so only as in **(v17)** "Automatic tags"). |
| `tools` | array or null | **(v17)** See "`tools` (v17)". |
| `things` | array or null | **(v32)** See "`things` (v32)". |
| `thing` | object or null | **(v32)** See "`thing` (v32)". Not in `CaptureListItem`. |
| `foundVia` | object or null | **(v17)** See "`foundVia` (v17)". |
| `related` | array or null | **(v17)** See "`related` (v17)". Not in `CaptureListItem`. |
| `learnings` | array or null | **(v23)** See "Item fields (v23)". Not in `CaptureListItem`. |
| `learningCount` | int or null | **(v23)** Only in `CaptureListItem`. |
| `knownLearnings` | int or null | **(v23)** See "Item fields (v23)". |
| `creator` | object or null | **(v23)** See "Item fields (v23)". Not in `CaptureListItem`. |
| `hasText` | bool | **(v42)** See "`hasText` (v42)". Not in `CaptureListItem`. |
| `updatedAt` | string (ISO 8601) | **(v2)** The last change by the user: set to `receivedAt` at create, then to the server time by each PATCH that changes a value. Pipeline changes (`status`, `summary`, `links`, `steps`) do not change it. |

**(v2)** All timestamps use the fixed-width UTC format of `capturedAt`.
For items stored before v2, every response has all v2 fields: the store returns `tags` `[]`, `archivedAt` `null` and `updatedAt` equal to `receivedAt`.
The schema change is additive (CLAUDE.md, expand/contract).

## Item status (v2, pipeline)

| Status | Meaning for the user |
|---|---|
| `captured` | Stored and waiting for the pipeline. |
| `processing` | The worker runs the steps now. |
| `summarised` | Done. `summary` holds the text. |
| `needs-extractor` | The page cannot be read with the generic fetch (blocked, not HTML, too large, or too little text, D22). No summary. A later extractor can reprocess it. |
| `blocked-auth` | The worker cannot log in to Claude Code (D20). Reprocess after the token is renewed. |
| `failed` | A step failed for good, or the worker stopped after its maximum number of attempts (D18). A fetch of a non-public address fails with an error that starts with `blocked-address:` (SEC-1). |
| `processed` | **(v3)** Done, and the item's plan has no summary step, so there is no summary. No plan does this yet. |
| `blocked-quota` | **(v3)** The Claude Code usage limit is reached (BUG-3). The worker tries again by itself after a delay; the wait does not count as a failed attempt. No action needed. |

The worker never changes `summary` except when the summary step is done.
When the pipeline sets each status: `docs/pipeline-contract.md`.

## Step results (v2, pipeline)

Each entry in `steps`:

| Field | Type | Notes |
|---|---|---|
| `step` | string | **(v38)** `answers` (what the user said about guesses; not a step of a run), `fetch`, `extract`, `summarise`, **(v3)** `links`, `follow` (D90), `distil` (D83), `confirm` (D92), **(v17)** `repos`, **(D1072)** `things`, `found`, `articles` (D910, only in stored results of an earlier release), **(v23)** `learnings`, or `pipeline` (a worker-level result, for example "stopped after 5 attempts"). |
| `handler`, `version` | string | The handler name and version, for example `GenericHttpFetch` and `1`. |
| `status` | string | `done`, `needs-extractor`, `blocked-auth`, **(v3)** `blocked-quota`, or `failed`. |
| `startedAt`, `finishedAt` | string | Fixed-width UTC, like `capturedAt`. |
| `result` | object or null | Handler output. The fields per handler are in `docs/pipeline-contract.md`; clients must not depend on them. Untrusted text from the web: render it as text, never as HTML. |
| `error` | string or null | Why the step did not finish with `done`. |
| `runId` | string or null | **(v3)** The pipeline run that wrote the result. Results of one run share it. `null` for results written before v3. |
| `configHash` | string or null | **(v3)** A hash of what decides the handler's output (handler version, prompt text, model, relevant options). A new hash means a rerun can give a different result. `null` for results written before v3 and for `pipeline` results. |

## Client notes (v2)

### PWA

- New captures post `schemaVersion` 2 with the tags from the note page.
  A share that an older service worker saved can still post as `schemaVersion` 1.
- Cache the `GET /api/tags` response in IndexedDB.
  Refresh it when the app opens online and after each successful sync.
  Tag suggestions use the cache, so they work offline.
- Edits and deletes need the network (decided 2026-11-29).
  Offline, the client says so and keeps the user's input on screen; it does not queue them.
  Queuing edits offline may come later (then: on 404 drop a pending PATCH or DELETE, on 400 keep it and show the error, on 401 or 403 keep it and ask the user to log in).
- After a PATCH, replace the local copy with the item in the 200 response.
  **(v3)** It is a list item, like the items of `GET /api/captures`.
- **(v10)** The note page has an "Add to reading queue" switch, on by default, sent as `queue`.
  A share that waits offline keeps the value until it syncs.
  When the server may already hold the item with another queue value (the POST answered 200, or the switch changed after the body was sent), the PWA corrects it with the queue or done route.
  The stored share remembers that "off" was sent, so a later sync still corrects it after a lost response or a failed request.
- **(v10)** "Queue this" on an item calls `POST /api/captures/{id}/queue`.
  The Queue view uses `GET /api/queue` and the done route, and archives with the PATCH.

### Browser extension

- The extension calls the same endpoints on the app origin as the PWA.
  It sends the user's cookie session from the web host (`credentials: "include"`).
  There is no separate token.
- The extension needs host permission for the app origin.
  The server sends no CORS headers.
- The self-hosted host accepts a POST, PATCH or DELETE from the extension only when its origin (`chrome-extension://<id>` or `moz-extension://<uuid>`) is in `Auth:ExtensionOrigins`.
  Else the answer is 403 `forbidden-origin`.
- Cookie use from an extension context: tested on Edge (headless, 2026-11-29).
  The `SameSite=Lax; HttpOnly; Secure` cookie is sent with `fetch` from the popup when the extension has host access, and no CORS headers are needed.
  Chrome and Firefox are not tested yet.
- `client` is `extension/<version>`, for example `extension/1`.
  Bodies are `schemaVersion` 2.
- **(v10)** The extension has no queue switch and sends no `queue`, so its captures enter the queue.
- On 401 or 403 the extension opens `/.auth/login/{provider}` in a tab.
  It keeps the capture until a POST returns 200 or 201.
  On 400 it shows the error.
- The extension can fetch `GET /api/tags` for the same suggestions as the PWA.
