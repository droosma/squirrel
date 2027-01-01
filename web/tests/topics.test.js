import { test } from 'node:test';
import assert from 'node:assert/strict';
import { byLinks, getEntityItems, isBusy, listTopics, requestDigest } from '../lib/topics.js';

test('byLinks puts the most links first, then sorts by name, and itemCount wins over itemIds', () => {
  const entries = [
    { name: 'Cedar', itemIds: ['a'] },
    { name: 'Birch', itemIds: ['a', 'b'] },
    { name: 'Alder', itemIds: ['a'] },
    { name: 'Dogwood', itemIds: ['a'], itemCount: 9 },
  ];
  assert.deepEqual(byLinks(entries).map((entry) => entry.name), ['Dogwood', 'Birch', 'Alder', 'Cedar']);
  assert.equal(entries[0].name, 'Cedar');
});

test('isBusy is true for a requested or running run only', () => {
  assert.deepEqual(['requested', 'running', 'done', 'failed'].map((status) => isBusy({ status })), [true, true, false, false]);
  assert.equal(isBusy(null), false);
});

test('listTopics and requestDigest return null on an error and on a missing route', async () => {
  assert.equal(await listTopics(async () => ({ ok: false, status: 404 })), null);
  assert.equal(await listTopics(async () => { throw new Error('offline'); }), null);
  assert.equal(await requestDigest(async () => ({ status: 401 })), null);
  assert.deepEqual(await requestDigest(async () => ({ status: 202, json: async () => ({ runId: 'r', status: 'requested' }) })), { runId: 'r', status: 'requested' });
});

test('getEntityItems gives the part, tells a server without the route apart from a failure and encodes its parts (#1288)', async () => {
  const asked = [];
  const answer = (status, body) => async (path) => { asked.push(path); return { ok: status === 200, status, json: async () => body }; };
  const part = { items: [], itemCount: 0, continuationToken: null };

  assert.deepEqual(await getEntityItems('a b', 'c/d', null, answer(200, part)), part);
  assert.deepEqual(await getEntityItems('t', 'e', '7', answer(200, part)), part);
  assert.deepEqual(await getEntityItems('t', 'e', null, answer(404)), { unserved: true });
  assert.equal(await getEntityItems('t', 'e', null, answer(500)), null);
  assert.equal(await getEntityItems('t', 'e', null, answer(200, { entities: [] })), null);
  assert.equal(await getEntityItems('t', 'e', null, async () => { throw new Error('offline'); }), null);
  assert.deepEqual(asked.slice(0, 2), ['/api/topics/a%20b/entities/c%2Fd/items', '/api/topics/t/entities/e/items?continuationToken=7']);
});
