import { test } from 'node:test';
import assert from 'node:assert/strict';

test('launch reports flags, exit status and stderr at once when the browser ends without a DevTools port', async () => {
  process.env.BROWSER_PATH = process.execPath; // CANDIDATES reads this at import time; node exits at once on the flags below
  const { launch } = await import('../e2e/browser.mjs');
  await assert.rejects(launch(), (err) => /exit code \d+/.test(err.message)
    && err.message.includes('--remote-debugging-port=0')
    && err.message.includes('profile files:')
    && err.message.includes('stderr'));
});
