import { patchCapture, queueItem } from '../lib/list-api.js';
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { createMockApi } from '../e2e/mock-api.mjs';
import { compareEntries, formatEstimate, loadQueue, markDone, parseQueueFilters, unreadCount } from '../queue.js';

test('formatEstimate: read, listen, watch, under a minute, over an hour, null', () => {
  for (const [estimate, text] of [
    [{ seconds: 360, kind: 'read' }, '6 min read'],
    [{ seconds: 2520, kind: 'listen' }, '42 min listen'],
    [{ seconds: 725, kind: 'watch' }, '12 min watch'],
    [{ seconds: 20, kind: 'read' }, '1 min read'],
    [{ seconds: 3900, kind: 'watch' }, '1 h 5 min watch'],
    [{ seconds: 7200, kind: 'listen' }, '2 h listen'],
    [{ seconds: 3599, kind: 'read' }, '1 h read'],
    [null, ''],
    [undefined, ''],
  ]) assert.equal(formatEstimate(estimate), text, JSON.stringify(estimate));
});

const reply = (status, body) => async () => ({ ok: status < 300, status, json: async () => body });
const offline = async () => { throw new Error('offline'); };

test('loadQueue sends sort, topic, tag and token; errors come back as { error }', async () => {
  const urls = [];
  const ok = async (url) => { urls.push(url); return { ok: true, status: 200, json: async () => ({ items: [], continuationToken: null }) }; };
  assert.deepEqual(await loadQueue(undefined, ok), { items: [], continuationToken: null, unreadCount: undefined });
  await loadQueue({ sort: 'oldest', topic: 't 1', tag: 'ml', token: 'x|y' }, ok);
  assert.deepEqual(urls, ['/api/queue?sort=newest', '/api/queue?sort=oldest&topic=t+1&tag=ml&continuationToken=x%7Cy']);
  assert.equal((await loadQueue({}, reply(500, null))).error.status, 500);
  assert.equal((await loadQueue({}, offline)).error.offline, true);
});

test('markDone posts to the done route; 404 counts as done; other failures do not', async () => {
  let sent;
  await markDone('a/b', async (url, init) => { sent = [url, init.method]; return { ok: true, status: 204 }; });
  assert.deepEqual(sent, ['/api/captures/a%2Fb/done', 'POST']);
  assert.deepEqual(await markDone('a', reply(404, null)), { ok: true });
  assert.equal((await markDone('a', reply(500, null))).status, 500);
  assert.deepEqual(await markDone('a', offline), { offline: true });
});

test('Done and Archive both finish when the page is left (keepalive)', async () => {
  const sent = [];
  const send = async (url, init) => { sent.push([init.method, init.keepalive]); return { ok: true, status: 204, json: async () => null }; };
  await markDone('a', send);
  await patchCapture('a', { archived: true }, send);
  assert.deepEqual(sent, [['POST', true], ['PATCH', true]]);
});

test('unreadCount: the count of the server from a page of one, empty when it cannot be read', async () => {
  const urls = [];
  const ok = async (url) => { urls.push(url); return { ok: true, status: 200, json: async () => ({ items: [{}], continuationToken: 'more', unreadCount: 137 }) }; };
  assert.equal(await unreadCount(ok), '137');
  assert.deepEqual(urls, ['/api/queue?sort=newest&pageSize=1']);
  assert.equal(await unreadCount(reply(200, { items: [], continuationToken: null, unreadCount: 0 })), '0');
  assert.equal(await unreadCount(reply(200, { items: [], continuationToken: null })), '');
  assert.equal(await unreadCount(reply(404, null)), '');
});

test('compareEntries follows the contract order; parseQueueFilters reads the page URL', () => {
  const rows = [{ id: 'b', queuedAt: '1' }, { id: 'c', queuedAt: '2' }, { id: 'a', queuedAt: '1' }];
  const ids = (sort) => [...rows].sort((x, y) => compareEntries(x, y, sort)).map((r) => r.id);
  assert.deepEqual(ids('newest'), ['c', 'a', 'b']);
  assert.deepEqual(ids('oldest'), ['a', 'b', 'c']);
  assert.deepEqual(parseQueueFilters(new URLSearchParams('sort=oldest&topic=t1&tag=ML')), { sort: 'oldest', topic: 't1', tag: 'ml' });
  assert.deepEqual(parseQueueFilters(new URLSearchParams('sort=junk')), { sort: 'newest', topic: null, tag: null });
});

// The mock host answers the queue routes as docs/capture-contract.md v10 says, so the browser tests can trust it.
const mock = createMockApi();
let call;
before(async () => {
  const base = await mock.listen();
  call = (url, init) => fetch(`${base}${url}`, init);
  mock.seed(['a', 'b', 'c'].map((id) => ({ id, status: id === 'c' ? 'processing' : 'summarised', tags: id === 'a' ? ['ml'] : [] })));
  mock.seedQueue([{ id: 'a', queuedAt: '2026-11-01' }, { id: 'b', queuedAt: '2026-11-02' }, { id: 'c', queuedAt: '2026-11-03' }]);
});
after(() => mock.close());

test('mock queue: settled entries only, paging, tag filter, done and archive', async () => {
  const first = await loadQueue({ pageSize: 1 }, call);
  assert.deepEqual(first.items.map((i) => i.id), ['b']);
  assert.deepEqual((await loadQueue({ pageSize: 1, token: first.continuationToken }, call)).items.map((i) => i.id), ['a']);
  assert.deepEqual((await loadQueue({ tag: 'ml' }, call)).items.map((i) => i.id), ['a']);
  assert.equal((await markDone('b', call)).ok, true);
  await call('/api/captures/a', { method: 'PATCH', body: JSON.stringify({ archived: true }) });
  assert.deepEqual((await loadQueue({}, call)).items, []);
});

test('queueItem posts to the queue route: ok on 204, a failure keeps its status', async () => {
  const calls = [];
  const answer = (status) => async (url, init) => { calls.push([init.method, url]); return { status, ok: status === 204, type: 'basic', json: async () => null }; };
  assert.deepEqual(await queueItem('a/b', answer(204)), { ok: true });
  assert.deepEqual(calls, [['POST', '/api/captures/a%2Fb/queue']]);
  assert.deepEqual(await queueItem('a', answer(404)), { status: 404, error: null });
});
