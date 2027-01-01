import { test } from 'node:test';
import assert from 'node:assert/strict';
import { byLinks, isBusy, listTopics, requestDigest } from '../lib/topics.js';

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
