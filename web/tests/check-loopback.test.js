// The check that runs before the tests of a worker (factory.toml): it must fail quickly, not hang.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { checkLoopback } from '../../tools/check-loopback.mjs';

test('the loopback check passes on a computer that reaches itself', () => checkLoopback());

test('the loopback check fails in time when nothing answers', async () => {
  const started = Date.now();
  // 192.0.2.0/24 is for documentation: no host answers there.
  await assert.rejects(checkLoopback({ host: '192.0.2.1', port: 9, timeoutMs: 300 }));
  assert.ok(Date.now() - started < 3000);
});
