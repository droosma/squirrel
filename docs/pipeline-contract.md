# Pipeline contract

This is the internal contract between the Capture port, the processing queue, the pipeline worker and its handlers.
Clients do not see these shapes. The client contract is `docs/capture-contract.md`. The two files were one file before ARCH-4.
Change this file first, then the code. Every store and queue adapter must pass the shared adapter suite that implements it.

## Targets (D47)

Azure is a **capture-only** target: the Functions host, the Cosmos store and the Storage Queue. It stores captures and queues them.
The pipeline worker, the content store and later graph or vector stores run only on the self-hosted target (PostgreSQL).

| Part | Self-hosted (PostgreSQL) | Azure (capture-only) |
|---|---|---|
| Capture store | `captures` table | Cosmos container `items` |
| Processing queue | `queue_jobs` table | Storage Queue `captures` |
| Content store (artifacts) | `capture_contents` table | none. The worker refuses `Store:Provider` Cosmos |
| Pipeline worker | yes | no |

## Capture path: order of writes

1. Store the item (create; on conflict return 200 with the existing status, and do not enqueue again).
2. Enqueue the message.
3. If step 2 fails, return 201 anyway and log the error. The sweep (D19) re-enqueues items that stay in `captured`.

## Queue message (ProcessingQueue)

Plain JSON, UTF-8, no base64 wrapping. Message TTL is `-1` (never expires).

```json
{ "itemId": "<id>", "reason": "captured" }
```

| Field | Type | Notes |
|---|---|---|
| `itemId` | string | The item id. |
| `reason` | string | `captured`, `reprocess` or `sweep`. |
| `fromStep` | string, optional | Only with `reason` `reprocess`: `fetch` or `summarise`. Absent means `fetch`. |

The queue has leases (D29): a claim makes a job invisible for the lease and counts one attempt. The worker then completes, abandons or poisons it.
If the worker does nothing (for example, it crashed), the job is visible again when the lease ends.

## Worker rules

- A message can point to a deleted item. The worker then completes the job and does no work. Later writes to a deleted item do nothing; the worker never creates an item again.
- The worker skips a `captured` or `sweep` job when the item already has a final status (`summarised`, `needs-extractor`, `failed`, `blocked-auth`). It always runs a `reprocess` job.
- A claim with more attempts than `Worker:MaxAttempts` poisons the job and sets the item to `failed` with a `pipeline` step that says why (D18). So does a transient failure on the last allowed attempt.
- A transient failure (a handler throws) abandons the job with back-off: `RetryBaseDelay * 2^(attempt - 1)`, at most `RetryMaxDelay`.
- The sweep (D19) queues a `sweep` job for every item that stays in `captured` longer than `Worker:StuckAfter` after `receivedAt`.

## Pipeline steps

The worker (DESIGN.md D5, D6, D45) runs the steps `fetch`, `extract` and `summarise` in this order. For each step it picks one handler by `sourceType` and URL: the first registered handler that can handle the item.
A step with no handler ends the run with `needs-extractor`.

Item `status` (the client contract lists the values):

| Status | Set when |
|---|---|
| `processing` | The worker starts a run. |
| `summarised` | The summary step is done. `summary` holds the text. |
| `needs-extractor` | The fetch is blocked (401, 403, 429 after one retry, a login page), the content type is not HTML, the page is too large, or the extracted text is shorter than the minimum length (D22). No summary. |
| `blocked-auth` | The summary step cannot log in to Claude Code (D20). Reprocess after the token is renewed. |
| `failed` | A step failed for good (for example 404), or the worker stopped after its maximum number of attempts (D18). Also when the URL, or a redirect target, is not a public address: the fetch step error starts with `blocked-address:` (SEC-1). |

The worker never changes `summary` except when the summary step is done.

Each step result has the fields in the client contract ("CaptureItem", `steps`).
One entry per `step` + `handler` + `version`: a new run replaces the entry with the same three values and keeps entries of other handler versions (D6, D18).

`result` of the v1 handlers:

| Handler | Fields |
|---|---|
| `GenericHttpFetch` | `statusCode`, `finalUrl`, `contentType`, `length` (bytes) |
| `Readability` | `title`, `description`, `image`, `canonicalUrl`, `siteName`, `textLength`, and when text is stored: `contentRef` and `contentLength` |
| `ClaudeCodeHeadless` | `summary`, `suggestedTags` (at most 5, only tags that exist, D39; the worker does not apply them), `model` |

## Content store

Large text (the extracted text) is not in the item. It is in the content store, and the step result's `contentRef` names it. Deleting the item deletes its content.
A reprocess with `fromStep` `summarise` reads the text of the latest done `extract` step. When no text is stored, the worker runs every step.
