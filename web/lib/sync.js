// Sync logic for the service worker. The store and fetch are injected, so node --test can run it.
import { normalizeNote, SCHEMA_VERSION, STATE, toRequestBody } from './capture.js';
import { normalizeTags } from './tags.js';
import { markDone, patchCapture, queueItem } from './list-api.js';

export const SYNC_TAG = 'squirrel-sync';
export const CAPTURES_ENDPOINT = '/api/captures';
export const NOTE_WAIT_MS = 10 * 60 * 1000;

/** The kv key of the note page's draft for one share (lib/draft.js). */
export const noteDraftKey = (id) => `draft:note:${id}`;

/**
 * Posts every record in state pending-sync to POST /api/captures, oldest first.
 * First promotes pending-note records older than 10 minutes to pending-sync.
 *
 * - 200/201: delete the local record. The server list shows it from then on. CQ-1: when the record changed during the
 *   POST (Save on the note page), or the answer is 200 (the server ignored the body), send the note and tags with PATCH
 *   first and keep the record until the PATCH works. The same holds for the reading queue switch: when the server may
 *   not have the record's latest `queue` value, add the item to the queue or mark it done before the record goes.
 * - 400, 413, 415: set state rejected and keep the error body, so the user sees why.
 * - 401, 403 or a redirect: keep pending, stop, and report `auth`.
 * - network error or 5xx: keep pending and report `retry` (Background Sync tries again).
 * - other status: keep pending, no retry request.
 *
 * store: { listByState(state), get(id), put(record), remove(id), getValue(key) }
 * Returns { synced, rejected, pending, auth: null | 'required' | 'forbidden', retry }.
 */
export async function syncPending({ store, fetchFn, now = () => new Date() }) {
  await promoteStaleNotes(store, now());
  const records = (await store.listByState(STATE.pendingSync))
    .sort((a, b) => a.capturedAt.localeCompare(b.capturedAt));
  const result = { synced: 0, rejected: 0, pending: 0, auth: null, retry: false };

  for (const record of records) {
    let res;
    try {
      res = await fetchFn(CAPTURES_ENDPOINT, {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify(toRequestBody(record)),
        credentials: 'same-origin',
        redirect: 'manual', // D11: a login redirect must not look like success.
      });
    } catch {
      result.retry = true;
      continue;
    }

    if (res.status === 200 || res.status === 201) {
      const patched = await patchLatest(store, record, res.status === 200, fetchFn);
      if (patched === 'done') {
        result.synced++;
      } else if (patched === 'auth') {
        result.auth = 'required';
        break;
      } else {
        result.retry = true;
      }
    } else if (res.status === 400 || res.status === 413 || res.status === 415) {
      await store.put({ ...record, state: STATE.rejected, error: await readError(res), updatedAt: now().toISOString() });
      result.rejected++;
    } else if (res.status === 401 || res.status === 403 || res.type === 'opaqueredirect') {
      result.auth = res.status === 403 ? 'forbidden' : 'required';
      break; // Every other record gets the same answer.
    } else if (res.status >= 500) {
      result.retry = true;
    }
  }

  result.pending = records.length - result.synced - result.rejected;
  return result;
}

// Removes the record once the server has its latest note, tags and queue value. Returns 'done', 'auth' or 'retry'.
// shortcut: a Save between the last get() and remove() is still lost (IndexedDB has no compare-and-delete), narrow window.
// existed: the POST answered 200, so the server ignored the body, and the item can be in the queue already.
async function patchLatest(store, sent, existed, fetchFn) {
  let current = sent;
  let queued = existed || sent.queue !== false;
  for (let force = existed && Boolean(sent.note || sent.tags?.length); ; force = false) {
    const latest = await store.get(sent.id);
    if (!latest) return 'done';
    if (!force && latest.updatedAt === current.updatedAt) {
      const wanted = latest.queue !== false;
      if (wanted === queued) {
        await store.remove(sent.id);
        return 'done';
      }
      const out = await (wanted ? queueItem : markDone)(sent.id, fetchFn);
      if (!out.ok) return failed(out);
      queued = wanted;
      continue; // read the record again: it can have changed during the request
    }
    const body = { note: latest.note };
    if (latest.schemaVersion === SCHEMA_VERSION) body.tags = normalizeTags(latest.tags);
    const out = await patchCapture(sent.id, body, fetchFn);
    if (!out.ok) return failed(out);
    current = latest;
  }
}

const failed = (out) => (out.status === 401 || out.status === 403 ? 'auth' : 'retry');

/**
 * D11: a share must not stay on the device forever. A pending-note record older than
 * NOTE_WAIT_MS (by capturedAt) becomes pending-sync. BUG-1: when the note page saved a draft for it, the record
 * takes the draft's note and tags, so typed input is not lost. The draft stays: a later save on the note page
 * sends PATCH. Without a draft, the note stays unchanged (empty).
 * S1: only a record the user saw (`seen`, set by the first trusted input on the note page) is promoted. A cross-site
 * form POST to /share-target never gets one, so it waits on the list for Save or Discard.
 */
export async function promoteStaleNotes(store, at) {
  const cutoff = at.getTime() - NOTE_WAIT_MS;
  for (const record of await store.listByState(STATE.pendingNote)) {
    if (record.seen === true && Date.parse(record.capturedAt) <= cutoff) {
      const draft = await store.getValue(noteDraftKey(record.id)).catch(() => null);
      await store.put({ ...record, ...fromDraft(draft), state: STATE.pendingSync, updatedAt: at.toISOString() });
    }
  }
}

// The note and tags of a note page draft ({ note, tags, tagInput }), like a save on the note page sends them.
// With tags, the record is schemaVersion 2. A note that is not valid (too long) leaves the record's note.
function fromDraft(draft) {
  if (!draft) return {};
  const { note, error } = normalizeNote(draft.note);
  return {
    schemaVersion: SCHEMA_VERSION,
    tags: normalizeTags([...(draft.tags ?? []), draft.tagInput ?? '']),
    ...(error ? {} : { note }),
  };
}

async function readError(res) {
  let body = null;
  try {
    body = await res.json();
  } catch {
    // The body is not JSON. Keep the status only.
  }
  return {
    status: res.status,
    error: typeof body?.error === 'string' ? body.error : 'bad-request',
    message: typeof body?.message === 'string' ? body.message : 'The server rejected this capture.',
  };
}
