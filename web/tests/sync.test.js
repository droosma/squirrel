import { test } from 'node:test';
import assert from 'node:assert/strict';
import { buildCapture } from '../lib/capture.js';
import { CAPTURES_ENDPOINT, noteDraftKey, syncPending } from '../lib/sync.js';

function memoryStore(records, values = {}) {
  const map = new Map(records.map((r) => [r.id, r]));
  return {
    map,
    async get(id) { return map.get(id); },
    async getValue(key) { return values[key]; },
    async listByState(state) { return [...map.values()].filter((r) => r.state === state); },
    async put(record) { map.set(record.id, record); },
    async remove(id) { map.delete(id); },
  };
}

function record(id, minute, state = 'pending-sync') {
  return { ...buildCapture({ text: `https://a.com/${id}` }, { id, now: new Date(Date.UTC(2026, 0, 1, 0, minute)) }), state };
}

function respond(status, body) {
  return { status, type: 'basic', json: async () => { if (body === undefined) throw new Error('no body'); return body; } };
}

test('201 and 200 delete the local record; the body has only contract fields', async () => {
  const store = memoryStore([record('a', 1), record('b', 2)]);
  const calls = [];
  const result = await syncPending({
    store,
    fetchFn: async (url, init) => { calls.push({ url, init }); return respond(calls.length === 1 ? 201 : 200); },
  });
  assert.equal(result.synced, 2);
  assert.equal(result.pending, 0);
  assert.equal(store.map.size, 0);
  assert.equal(calls[0].url, CAPTURES_ENDPOINT);
  assert.equal(calls[0].init.method, 'POST');
  assert.equal(calls[0].init.redirect, 'manual');
  const body = JSON.parse(calls[0].init.body);
  assert.equal(body.id, 'a');
  assert.equal(body.state, undefined);
  assert.equal(body.schemaVersion, 2);
  assert.deepEqual(body.tags, []);
});

test('a pending v1 record (older service worker) and a v2 record both sync, each in its own version', async () => {
  const v1 = { schemaVersion: 1, id: 'old', url: null, title: null, text: 'https://a.com/old', note: 'n', capturedAt: '2026-01-01T00:00:00.000Z', client: 'pwa/1', state: 'pending-sync' };
  const v2 = { ...record('new', 2), tags: ['rust', 'go'] };
  const store = memoryStore([v1, v2]);
  const bodies = [];
  const result = await syncPending({ store, fetchFn: async (_u, init) => { bodies.push(JSON.parse(init.body)); return respond(201); } });
  assert.equal(result.synced, 2);
  assert.deepEqual(bodies[0], { schemaVersion: 1, id: 'old', url: null, title: null, text: 'https://a.com/old', note: 'n', capturedAt: '2026-01-01T00:00:00.000Z', client: 'pwa/1' });
  assert.equal(bodies[1].schemaVersion, 2);
  assert.deepEqual(bodies[1].tags, ['rust', 'go']);
});

test('posts oldest first and ignores records in other states', async () => {
  const store = memoryStore([record('new', 9), record('old', 1), record('draft', 0, 'pending-note'), record('bad', 0, 'rejected')]);
  const ids = [];
  await syncPending({
    store,
    fetchFn: async (_u, init) => { ids.push(JSON.parse(init.body).id); return respond(201); },
    now: () => new Date(Date.UTC(2026, 0, 1, 0, 5)), // the draft is 5 minutes old, so it stays
  });
  assert.deepEqual(ids, ['old', 'new']);
  assert.ok(store.map.has('draft'));
  assert.ok(store.map.has('bad'));
});

test('400 marks the record rejected with the error body', async () => {
  const store = memoryStore([record('a', 1)]);
  const result = await syncPending({
    store,
    fetchFn: async () => respond(400, { error: 'no-url', message: 'No URL could be resolved.' }),
    now: () => new Date(0),
  });
  assert.equal(result.rejected, 1);
  const saved = store.map.get('a');
  assert.equal(saved.state, 'rejected');
  assert.deepEqual(saved.error, { status: 400, error: 'no-url', message: 'No URL could be resolved.' });
});

test('400 without a JSON body still marks the record rejected', async () => {
  const store = memoryStore([record('a', 1)]);
  await syncPending({ store, fetchFn: async () => respond(400) });
  assert.equal(store.map.get('a').state, 'rejected');
  assert.equal(store.map.get('a').error.error, 'bad-request');
});

test('401 keeps everything pending, stops, and reports auth required', async () => {
  const store = memoryStore([record('a', 1), record('b', 2)]);
  let calls = 0;
  const result = await syncPending({ store, fetchFn: async () => { calls++; return respond(401); } });
  assert.equal(calls, 1);
  assert.equal(result.auth, 'required');
  assert.equal(result.pending, 2);
  assert.equal(result.retry, false);
  assert.equal(store.map.get('a').state, 'pending-sync');
});

test('403 reports forbidden; a redirect is treated as auth required', async () => {
  const forbidden = await syncPending({ store: memoryStore([record('a', 1)]), fetchFn: async () => respond(403) });
  assert.equal(forbidden.auth, 'forbidden');
  const redirected = await syncPending({
    store: memoryStore([record('a', 1)]),
    fetchFn: async () => ({ status: 0, type: 'opaqueredirect' }),
  });
  assert.equal(redirected.auth, 'required');
  assert.equal(redirected.pending, 1);
});

test('network error and 5xx keep the record pending and ask for a retry', async () => {
  const store = memoryStore([record('a', 1), record('b', 2), record('c', 3)]);
  const answers = [() => { throw new TypeError('Failed to fetch'); }, () => respond(503), () => respond(201)];
  let i = 0;
  const result = await syncPending({ store, fetchFn: async () => answers[i++]() });
  assert.equal(result.retry, true);
  assert.equal(result.pending, 2);
  assert.equal(result.synced, 1);
  assert.equal(store.map.get('a').state, 'pending-sync');
  assert.equal(store.map.get('b').state, 'pending-sync');
  assert.equal(store.map.has('c'), false);
});

test('pending-note older than 10 minutes is promoted and posted; a newer one waits', async () => {
  const at = new Date(Date.UTC(2026, 0, 1, 1, 0)); // 01:00
  const stale = { ...record('stale', 49, 'pending-note'), seen: true }; // 00:49, 11 minutes old
  const edge = { ...record('edge', 50, 'pending-note'), seen: true }; // 00:50, exactly 10 minutes old
  const fresh = { ...record('fresh', 55, 'pending-note'), seen: true }; // 00:55, 5 minutes old
  const store = memoryStore([stale, edge, fresh]);
  const posted = [];
  const result = await syncPending({
    store,
    fetchFn: async (_u, init) => { posted.push(JSON.parse(init.body)); return respond(401); },
    now: () => at,
  });
  assert.equal(store.map.get('stale').state, 'pending-sync');
  assert.equal(store.map.get('stale').note, null);
  assert.equal(store.map.get('edge').state, 'pending-sync');
  assert.equal(store.map.get('fresh').state, 'pending-note');
  assert.equal(posted[0].id, 'stale');
  assert.equal(posted[0].note, null);
  assert.equal(result.pending, 2);
});

test('S1: a stale pending-note that was never seen is not promoted or posted', async () => {
  const store = memoryStore([record('planted', 0, 'pending-note')]);
  const posted = [];
  await syncPending({ store, fetchFn: async (_u, init) => { posted.push(init.body); return respond(201); }, now: () => new Date(Date.UTC(2026, 0, 1, 1, 0)) });
  assert.equal(store.map.get('planted').state, 'pending-note');
  assert.equal(posted.length, 0);
});

test('an unexpected 4xx keeps the record pending without a retry request', async () => {
  const store = memoryStore([record('a', 1)]);
  const result = await syncPending({ store, fetchFn: async () => respond(404) });
  assert.equal(result.pending, 1);
  assert.equal(result.retry, false);
});

test('BUG-1: a stale pending-note with a note page draft is promoted with the draft note and tags', async () => {
  const at = new Date(Date.UTC(2026, 0, 1, 1, 0));
  const typed = { ...record('typed', 30, 'pending-note'), schemaVersion: 1, seen: true }; // also a v1 record from an older worker
  const tooLong = { ...record('long', 31, 'pending-note'), seen: true };
  const store = memoryStore([typed, tooLong], {
    [noteDraftKey('typed')]: { note: '  half a thought ', tags: ['Rust'], tagInput: 'Machine Learning' },
    [noteDraftKey('long')]: { note: 'x'.repeat(2001), tags: [], tagInput: '' },
  });
  const posted = [];
  await syncPending({ store, fetchFn: async (_u, init) => { posted.push(JSON.parse(init.body)); return respond(401); }, now: () => at });
  assert.equal(posted[0].id, 'typed');
  assert.equal(posted[0].schemaVersion, 2);
  assert.equal(posted[0].note, 'half a thought');
  assert.deepEqual(posted[0].tags, ['rust', 'machine-learning']);
  const long = store.map.get('long');
  assert.equal(long.state, 'pending-sync');
  assert.equal(long.note, null, 'a note that is not valid keeps the record note');
});

test('BUG-1: a draft that cannot be read does not stop the promotion', async () => {
  const store = memoryStore([{ ...record('a', 0, 'pending-note'), seen: true }]);
  store.getValue = async () => { throw new Error('IndexedDB error'); };
  const result = await syncPending({ store, fetchFn: async () => respond(201), now: () => new Date(Date.UTC(2026, 0, 1, 1, 0)) });
  assert.equal(result.synced, 1);
});

for (const status of [413, 415]) {
  test(`${status} marks the record rejected with a reason and does not retry`, async () => {
    const store = memoryStore([record('a', 1)]);
    const result = await syncPending({ store, fetchFn: async () => respond(status) });
    assert.equal(result.rejected, 1);
    assert.equal(result.retry, false);
    assert.equal(store.map.get('a').state, 'rejected');
    assert.equal(store.map.get('a').error.status, status);
    assert.ok(store.map.get('a').error.message);
  });
}

test('503 keeps the record pending', async () => {
  const store = memoryStore([record('a', 1)]);
  const result = await syncPending({ store, fetchFn: async () => respond(503) });
  assert.equal(result.retry, true);
  assert.equal(store.map.get('a').state, 'pending-sync');
});

test('CQ-1: a note saved while the POST runs is sent with PATCH, and the record goes after it', async () => {
  const store = memoryStore([record('a', 1)]);
  const calls = [];
  const events = [];
  const origRemove = store.remove;
  store.remove = async (id) => { events.push('remove'); return origRemove(id); };
  const result = await syncPending({
    store,
    fetchFn: async (url, init) => {
      calls.push({ url, method: init.method, body: init.body });
      if (init.method === 'POST') {
        const r = store.map.get('a');
        store.map.set('a', { ...r, schemaVersion: 2, note: 'late', tags: ['x'], updatedAt: '2030-01-01T00:00:00.000Z' });
        return respond(201);
      }
      events.push('patch');
      return { status: 200, ok: true, type: 'basic', json: async () => ({}) };
    },
  });
  assert.deepEqual(calls.map((c) => c.method), ['POST', 'PATCH']);
  assert.equal(calls[1].url, `${CAPTURES_ENDPOINT}/a`);
  assert.deepEqual(JSON.parse(calls[1].body), { note: 'late', tags: ['x'] });
  assert.deepEqual(events, ['patch', 'remove']);
  assert.equal(result.synced, 1);
});

test('CQ-1: a failed PATCH keeps the record; the next sync (POST answers 200) sends the PATCH again', async () => {
  const store = memoryStore([{ ...record('a', 1), note: 'first' }]);
  let patchOk = false;
  const methods = [];
  const fetchFn = async (url, init) => {
    methods.push(init.method);
    if (init.method === 'POST') {
      if (methods.length === 1) store.map.set('a', { ...store.map.get('a'), note: 'late', updatedAt: '2030-01-01T00:00:00.000Z' });
      return respond(methods.length === 1 ? 201 : 200);
    }
    return patchOk ? { status: 200, ok: true, type: 'basic', json: async () => ({}) } : { status: 503, ok: false, type: 'basic', json: async () => null };
  };
  const first = await syncPending({ store, fetchFn });
  assert.equal(first.retry, true);
  assert.equal(store.map.size, 1);
  patchOk = true;
  await syncPending({ store, fetchFn });
  assert.deepEqual(methods, ['POST', 'PATCH', 'POST', 'PATCH']);
  assert.equal(store.map.size, 0);
});

// Runs one sync of a record and returns the requests. `during` changes the record while the POST runs.
async function syncQueue(fields, { status = 201, during, routeStatus = 204 } = {}) {
  const store = memoryStore([{ ...record('a', 1), ...fields }]);
  const calls = [];
  const result = await syncPending({
    store,
    fetchFn: async (url, init) => {
      calls.push({ url, body: init.body && JSON.parse(init.body) });
      if (url !== CAPTURES_ENDPOINT) return { status: routeStatus, ok: routeStatus === 204, type: 'basic', json: async () => null };
      if (during) store.map.set('a', { ...store.map.get('a'), ...during, updatedAt: '2030-01-01T00:00:00.000Z' });
      return respond(status);
    },
  });
  return { store, calls, result, urls: calls.map((c) => c.url) };
}

test('an offline share with the queue switch off syncs with queue false and no other request', async () => {
  const { calls, store } = await syncQueue({ queue: false });
  assert.equal(calls.length, 1);
  assert.equal(calls[0].body.queue, false);
  assert.equal(store.map.size, 0);
});

test('the switch turned off while the POST runs, or on a 200 retry, marks the item done', async () => {
  const during = await syncQueue({ queue: true }, { during: { queue: false } });
  assert.deepEqual(during.urls.filter((u) => u.endsWith('/done')), [`${CAPTURES_ENDPOINT}/a/done`]);
  assert.equal(during.store.map.size, 0);
  const retry = await syncQueue({ queue: false }, { status: 200 });
  assert.deepEqual(retry.urls, [CAPTURES_ENDPOINT, `${CAPTURES_ENDPOINT}/a/done`]);
});

test('the switch turned on while the POST runs adds the item to the queue', async () => {
  const { urls } = await syncQueue({ queue: false }, { during: { queue: true } });
  assert.ok(urls.includes(`${CAPTURES_ENDPOINT}/a/queue`));
});

// Two syncs of one record: the first ends with a failure, the second gets 200. Returns the requests of the second.
async function syncTwice(fields, { first, between }) {
  const store = memoryStore([{ ...record('a', 1), ...fields }]);
  const urls = [];
  let run = 1;
  const fetchFn = async (url) => {
    if (run === 2) urls.push(url);
    if (run === 1) return first(url, store);
    return url === CAPTURES_ENDPOINT ? respond(200) : { status: 204, ok: true, type: 'basic', json: async () => null };
  };
  await syncPending({ store, fetchFn });
  assert.equal(store.map.size, 1);
  between?.(store);
  run = 2;
  await syncPending({ store, fetchFn });
  assert.equal(store.map.size, 0);
  return urls;
}

const turnSwitch = (store, queue) => store.map.set('a', { ...store.map.get('a'), queue, updatedAt: `2030-01-0${queue ? 2 : 1}T00:00:00.000Z` });
const unavailable = { status: 503, ok: false, type: 'basic', json: async () => null };

test('queue turned on during the POST and /queue fails: the next sync (200) adds the item', async () => {
  const urls = await syncTwice({ queue: false }, {
    first: (url, store) => {
      if (url !== CAPTURES_ENDPOINT) return unavailable;
      turnSwitch(store, true);
      return respond(201);
    },
  });
  assert.deepEqual(urls, [CAPTURES_ENDPOINT, `${CAPTURES_ENDPOINT}/a/queue`]);
});

test('the response to a queue false POST is lost, then the switch is turned on: the next sync (200) adds the item', async () => {
  const urls = await syncTwice({ queue: false }, {
    first: () => { throw new TypeError('offline'); },
    between: (store) => turnSwitch(store, true),
  });
  assert.deepEqual(urls, [CAPTURES_ENDPOINT, `${CAPTURES_ENDPOINT}/a/queue`]);
});

test('marked done, then turned on again while /queue fails: the next sync (200) adds the item', async () => {
  const urls = await syncTwice({ queue: true }, {
    first: (url, store) => {
      if (url === CAPTURES_ENDPOINT) { turnSwitch(store, false); return respond(201); }
      if (url.endsWith('/queue')) return unavailable;
      if (url.endsWith('/done')) turnSwitch(store, true);
      return { status: 204, ok: true, type: 'basic', json: async () => null };
    },
  });
  assert.deepEqual(urls, [CAPTURES_ENDPOINT, `${CAPTURES_ENDPOINT}/a/queue`]);
});

test('a failed queue correction keeps the record for the next sync', async () => {
  const { store, result } = await syncQueue({ queue: false }, { status: 200, routeStatus: 503 });
  assert.equal(store.map.size, 1);
  assert.equal(result.retry, true);
});
