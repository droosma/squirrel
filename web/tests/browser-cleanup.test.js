import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { browserPids, findBrowser, reapStale } from '../e2e/browser.mjs';

const skip = (!existsSync('/proc/self/cmdline') && 'needs /proc') || (!findBrowser() && 'no Chromium browser');

/** Starts a browser in a child node process, which then waits until it is ended. */
async function startOwner(t) {
  const module = new URL('../e2e/browser.mjs', import.meta.url).href;
  const script = `const { launch } = await import(${JSON.stringify(module)});
    const browser = await launch();
    console.log(browser.profile);
    setInterval(() => {}, 1000);`;
  const child = spawn(process.execPath, ['--input-type=module', '-e', script], { stdio: ['ignore', 'pipe', 'inherit'] });
  t.after(() => child.kill('SIGKILL'));
  const [line] = await once(child.stdout, 'data', { signal: AbortSignal.timeout(60000) });
  const profile = String(line).trim();
  assert.ok(browserPids([profile]).length > 0, 'the browser runs');
  return { child, profile };
}

/** A killed process leaves /proc a moment later. */
async function assertGone(profile) {
  for (let i = 0; i < 50 && browserPids([profile]).length; i++) await new Promise((resolve) => setTimeout(resolve, 100));
  assert.deepEqual(browserPids([profile]), []);
  assert.equal(existsSync(profile), false, `${profile} is removed`);
}

for (const signal of ['SIGTERM', 'SIGINT']) {
  test(`${signal} to the test process ends its browser and removes the profile`, { skip }, async (t) => {
    const { child, profile } = await startOwner(t);
    const exited = once(child, 'exit');
    child.kill(signal);
    assert.deepEqual(await exited, [null, signal]);
    await assertGone(profile);
  });
}

test('the next run ends the browser of a test process that was killed', { skip }, async (t) => {
  const { child, profile } = await startOwner(t);
  const exited = once(child, 'exit');
  child.kill('SIGKILL');
  await exited;
  reapStale();
  await assertGone(profile);
});
