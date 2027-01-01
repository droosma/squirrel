import { test } from 'node:test';
import assert from 'node:assert/strict';

test('launch reports flags, exit status and stderr at once when the browser ends without a DevTools port', async (t) => {
  t.mock.method(console, 'warn', () => {}); // #1170: one line for each of the 3 starts
  process.env.BROWSER_PATH = process.execPath; // CANDIDATES reads this at import time; node exits at once on the flags below
  const { launch } = await import('../e2e/browser.mjs');
  await assert.rejects(launch(), (err) => /exit code \d+/.test(err.message)
    && err.message.includes('--remote-debugging-port=0')
    && err.message.includes('profile files:')
    && err.message.includes('stderr'));
});

test('playwrightChromium finds the newest chromium build under chrome-linux* and ignores other browsers', async (t) => {
  const { mkdtempSync, mkdirSync, rmSync, writeFileSync } = await import('node:fs');
  const { tmpdir } = await import('node:os');
  const { join } = await import('node:path');
  const { playwrightChromium } = await import('../e2e/browser.mjs');
  const cache = mkdtempSync(join(tmpdir(), 'squirrel-pw-cache-'));
  t.after(() => rmSync(cache, { recursive: true, force: true }));
  assert.equal(playwrightChromium(cache), null);
  assert.equal(playwrightChromium(join(cache, 'missing')), null);
  for (const dir of ['firefox-9/chrome-linux64', 'chromium-1208/chrome-linux-arm64', 'chromium-1255/chrome-linux-arm64']) {
    mkdirSync(join(cache, dir), { recursive: true });
    writeFileSync(join(cache, dir, 'chrome'), '');
  }
  assert.equal(playwrightChromium(cache), join(cache, 'chromium-1255', 'chrome-linux-arm64', 'chrome'));
});
