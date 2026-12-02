import assert from 'node:assert/strict';
import { test } from 'node:test';
import { delayFor, FINAL_STATUSES, isFinal, isSettled, LIMIT_MS, liveLabel, shouldPoll, stepsSignature } from '../lib/watch.js';

test('final statuses', () => {
  assert.deepEqual(FINAL_STATUSES.filter((s) => !isFinal(s)), []);
  for (const s of ['captured', 'processing', 'unknown', undefined]) assert.equal(isFinal(s), false);
});

test('backoff 2 s, 5 s, 15 s, then 30 s', () => {
  assert.deepEqual([0, 1, 2, 3, 4, 50].map(delayFor), [2000, 5000, 15000, 30000, 30000, 30000]);
});

test('polling stops after the limit and pauses while hidden', () => {
  assert.equal(shouldPoll({ hidden: false, elapsedMs: LIMIT_MS - 1 }), true);
  assert.equal(shouldPoll({ hidden: false, elapsedMs: LIMIT_MS }), false);
  assert.equal(shouldPoll({ hidden: true, elapsedMs: 0 }), false);
});

test('a reprocessed final item settles only when its steps or status change', () => {
  const before = { status: 'summarised', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }] };
  const baseline = { status: before.status, signature: stepsSignature(before) };
  assert.equal(isSettled(before, baseline), false);
  assert.equal(isSettled({ ...before, status: 'processing' }, baseline), false);
  assert.equal(isSettled({ status: 'summarised', steps: [{ step: 'fetch', status: 'done', runId: 'r2' }] }, baseline), true);
  assert.equal(isSettled({ status: 'failed', steps: before.steps }, baseline), true);
});

test('a captured item settles when it gets a final status', () => {
  const baseline = { status: 'captured', signature: stepsSignature({}) };
  assert.equal(isSettled({ status: 'captured' }, baseline), false);
  assert.equal(isSettled({ status: 'summarised', steps: [] }, baseline), true);
});

test('live labels', () => {
  assert.equal(liveLabel('processing'), 'Processing…');
  assert.equal(liveLabel('captured'), 'Queued…');
});
