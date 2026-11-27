// Sync logic for the service worker. The store and fetch are injected, so node --test can run it.
import { STATE, toRequestBody } from './capture.js';

export const SYNC_TAG = 'squirrel-sync';
export const CAPTURES_ENDPOINT = '/api/captures';
export const NOTE_WAIT_MS = 10 * 60 * 1000;

/**
 * Posts every record in state pending-sync to POST /api/captures, oldest first.
 * First promotes pending-note records older than 10 minutes to pending-sync.
 *
 * - 200/201: delete the local record. The server list shows it from then on.
 * - 400: set state rejected and keep the error body, so the user sees why.
 * - 401, 403 or a redirect: keep pending, stop, and report `auth`.
 * - network error or 5xx: keep pending and report `retry` (Background Sync tries again).
 * - other status: keep pending, no retry request.
 *
 * store: { listByState(state), put(record), remove(id) }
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
      await store.remove(record.id);
      result.synced++;
    } else if (res.status === 400) {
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

/**
 * D11: a share must not stay on the device forever. A pending-note record older than
 * NOTE_WAIT_MS (by capturedAt) becomes pending-sync with its note unchanged (empty).
 */
export async function promoteStaleNotes(store, at) {
  const cutoff = at.getTime() - NOTE_WAIT_MS;
  for (const record of await store.listByState(STATE.pendingNote)) {
    if (Date.parse(record.capturedAt) <= cutoff) {
      await store.put({ ...record, state: STATE.pendingSync, updatedAt: at.toISOString() });
    }
  }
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
