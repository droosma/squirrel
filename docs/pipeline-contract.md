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
| `kind` | string, optional | What the job does. Absent (null) means `pipeline`: run the item's plan. No other kind exists yet. A worker that does not know the kind poisons the job. |
| `lane` | string, optional | The lane of the job. Absent (null) means the default lane. Lane names: 1 to 20 characters, lowercase `a-z` and `0-9`, not `poison` and not `default`. |

Absent optional fields are not written, so a message of the previous release is a valid message.

### Leases (D29)

A claim makes one job of one lane invisible for the lease and counts one attempt. The worker then completes, abandons, releases or poisons it.
If the worker does nothing (for example, it crashed), the job is visible again when the lease ends.

| Operation | Effect | Lease lost |
|---|---|---|
| `Claim(lease, lane)` | The next visible job of the lane (null = default lane), or none. Attempts goes up by one. Other lanes are not touched. | — |
| `Renew(job, lease)` | The job stays invisible for `lease` from now. Returns the job with the lease token to use from now on (a Storage Queue update gives a new token). | returns none, nothing changes |
| `Complete(job)` | Deletes the job. | false, nothing changes |
| `Abandon(job, delay)` | The job is visible again after `delay`. The attempt counts. | false, nothing changes |
| `Release(job, delay)` | Like abandon, but the attempt does not count: the next claim has the same attempts as this one. For a stop that is not the job's fault (shutdown, usage limit). | false, nothing changes |
| `Poison(job)` | Moves the job to the poison store, where no claim returns it. | false, nothing changes |
| `IsEmpty()` | True when the queue holds no job in any lane: none visible, leased or delayed. Poisoned jobs do not count. | — |

The lease is lost when a later claim or an abandon, release or poison has the job, or when the job is gone.

### Adapters

| Adapter | Lanes | Attempts | Release |
|---|---|---|---|
| PostgreSQL | column `lane` (null = default); also column `kind` | column `attempts` | `attempts - 1` |
| Storage Queue | one queue per lane: the default lane is `captures`, lane `x` is `captures-x` (made on the first enqueue). One poison queue `captures-poison` for all lanes | the dequeue count plus `priorAttempts` | sends a copy with `priorAttempts` = attempts - 1 and deletes the claimed message |
| In memory | a field per job | a field per job | attempts - 1 |

`priorAttempts` (integer, optional) is the Storage Queue adapter's own field in the message body: the claims of an earlier copy of the message. Other adapters and the worker ignore it.

## Worker rules

- A message can point to a deleted item. The worker then completes the job and does no work. Later writes to a deleted item do nothing; the worker never creates an item again.
- The worker skips a `captured` or `sweep` job when the item already has a final status (`summarised`, `needs-extractor`, `failed`, `blocked-auth`). It always runs a `reprocess` job.
- A claim with more attempts than `Worker:MaxAttempts` poisons the job and sets the item to `failed` with a `pipeline` step that says why (D18). So does a transient failure on the last allowed attempt.
- A transient failure (a handler throws) abandons the job with back-off: `RetryBaseDelay * 2^(attempt - 1)`, at most `RetryMaxDelay`.
- One worker loop. It claims from the lanes in `Worker:Lanes` (comma-separated, priority order, `default` is the default lane; default `default`): the first lane with a visible job wins. No parallel jobs.
- While a job runs, the worker renews its lease every third of `Worker:Lease`. When a renewal finds the lease lost, the worker stops the run and leaves the job and the item to the new claimer.
- Shutdown during a run: the worker stops the run, sets the item status back to the status it had before the run (when it is still `processing`), and releases the job (the attempt does not count).
- Complete, abandon, release and poison respect a lost lease: when one returns false, the worker logs it and changes nothing else. A lost lease on poison does not set the item to `failed`.
- The sweep (D19) runs only when the queue is empty (`IsEmpty`). Then it queues a `sweep` job for every item that stays in `captured` longer than `Worker:StuckAfter` after `receivedAt`. So it never queues a second job for an item that has one. Items stuck during a backlog wait until the backlog is done.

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
