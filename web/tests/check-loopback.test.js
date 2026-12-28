// The check that runs before the tests of a worker (factory.toml): it must fail quickly, not hang.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { checkLoopback } from '../../tools/check-loopback.mjs';

test('the loopback check passes on a computer that reaches itself', () => checkLoopback());

test('the loopback check fails in time when nothing answers', async () => {
  // 192.0.2.0/24 is for documentation: no host answers there.
  const fails = () => assert.rejects(checkLoopback({ host: '192.0.2.1', port: 9, timeoutMs: 300 }));
  await fails();
  // The fastest of 5 runs after one that does not count: a busy computer makes some runs slow, not all of them.
  const times = [];
  for (let run = 0; run < 5; run++) {
    const started = Date.now();
    await fails();
    times.push(Date.now() - started);
  }
  assert.ok(Math.min(...times) < 3000, `took ${times.join(', ')} ms`);
});
