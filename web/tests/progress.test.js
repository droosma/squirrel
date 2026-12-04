import assert from 'node:assert/strict';
import { test } from 'node:test';
import { barFor } from '../lib/progress.js';

test('barFor', () => {
  const none = { value: null, max: null };
  assert.deepEqual(barFor({ status: 'captured' }), { ...none, label: 'Queued…' });
  assert.deepEqual(barFor({ status: 'processing', progress: { step: 'summarise', index: 3, total: 4 } }), { value: 2, max: 4, label: 'Step 3 of 4: summarise' });
  assert.deepEqual(barFor({ status: 'processing' }), { ...none, label: 'Processing…' });
  assert.deepEqual(barFor({ status: 'processing', progress: null }), { ...none, label: 'Processing…' });
  assert.equal(barFor({ status: 'summarised' }), null);
});
