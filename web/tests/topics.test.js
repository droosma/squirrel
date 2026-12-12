import { test } from 'node:test';
import assert from 'node:assert/strict';
import { isBusy, listTopics, requestDigest, topicsByItem } from '../lib/topics.js';

test('isBusy is true for a requested or running run only', () => {
  assert.deepEqual(['requested', 'running', 'done', 'failed'].map((status) => isBusy({ status })), [true, true, false, false]);
  assert.equal(isBusy(null), false);
});

test('topicsByItem maps each item to the topics that hold it', () => {
  const map = topicsByItem([{ id: 't1', name: 'A', items: [{ id: 'i1' }, { id: 'i2' }] }, null, { id: 't2', name: 'B', items: [{ id: 'i1' }] }]);
  assert.deepEqual(map.get('i1'), [{ id: 't1', name: 'A' }, { id: 't2', name: 'B' }]);
  assert.deepEqual(map.get('i2'), [{ id: 't1', name: 'A' }]);
});

test('listTopics and requestDigest return null on an error and on a missing route', async () => {
  assert.equal(await listTopics(async () => ({ ok: false, status: 404 })), null);
  assert.equal(await listTopics(async () => { throw new Error('offline'); }), null);
  assert.equal(await requestDigest(async () => ({ status: 401 })), null);
  assert.deepEqual(await requestDigest(async () => ({ status: 202, json: async () => ({ runId: 'r', status: 'requested' }) })), { runId: 'r', status: 'requested' });
});
