import assert from 'node:assert/strict';
import { test } from 'node:test';
import { barFor, segmentsFor } from '../lib/progress.js';

test('barFor', () => {
  const none = { value: null, max: null };
  assert.deepEqual(barFor({ status: 'captured' }), { ...none, label: 'Queued…' });
  assert.deepEqual(barFor({ status: 'processing', progress: { step: 'summarise', index: 3, total: 4 } }), { value: 2, max: 4, label: 'Step 3 of 4: summarise' });
  assert.deepEqual(barFor({ status: 'processing' }), { ...none, label: 'Processing…' });
  assert.deepEqual(barFor({ status: 'processing', progress: null }), { ...none, label: 'Processing…' });
  assert.equal(barFor({ status: 'summarised' }), null);
});

test('segmentsFor', () => {
  assert.deepEqual(segmentsFor({ value: 0, max: 4 }), { count: 4, done: 0, now: 0 });
  assert.deepEqual(segmentsFor({ value: 2, max: 4 }), { count: 4, done: 2, now: 2 });
  assert.deepEqual(segmentsFor({ value: 3, max: 4 }), { count: 4, done: 3, now: 3 });
  assert.deepEqual(segmentsFor({ value: null, max: null }), { count: 4, done: 0, now: null });
});
