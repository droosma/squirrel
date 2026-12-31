// The pop-up while the server restarts or updates (#1134) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the screenshots, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';
import { popup, WAITING } from './restart-popup.mjs';

let mock;
let base;
let browser;
let p;
let pop;

const TOKEN = 'sk-ant-oat01-test-only-not-a-real-token';
const SETTINGS = () => ({
  proxyAddress: { source: 'server', isSet: true, value: '10.0.0.5' },
  publicAddress: { source: 'server', isSet: true, value: 'https://squirrel.example.com' },
  'microsoft.clientId': { source: 'server', isSet: false },
  'microsoft.clientSecret': { source: 'server', isSet: false },
  'microsoft.accounts': { source: 'server', isSet: false },
  'github.clientId': { source: 'stored', isSet: true, value: 'Iv1.demo', updatedAt: '2026-12-01T10:00:00.000Z' },
  'github.clientSecret': { source: 'stored', isSet: true, updatedAt: '2026-12-01T10:00:00.000Z' },
  'claude.token': { source: 'stored', isSet: true, last4: '9f3a', updatedAt: '2026-12-23T12:00:00.000Z' },
  'media.enabled': { source: 'server', isSet: null },
  'speech.endpoint': { source: 'server', isSet: null },
  'speech.key': { source: 'server', isSet: null },
});

const DIALOG = `document.querySelector('dialog.restart-dialog')`;
const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const media = (features) => browser.send('Emulation.setEmulatedMedia', { features }, p.sessionId);
const art = () => p.evaluate(`(() => { const img = ${DIALOG}.querySelector('img'); return img ? [new URL(img.src).pathname, img.naturalWidth > 0] : null; })()`);
const token = () => p.evaluate(`document.querySelector('[data-section="claude"] [data-result]').textContent`);
const minuteIsOver = () => p.evaluate(`{ const real = Date.now; Date.now = () => real() + 61000; }`);
// Try again probes /health once before its new 60 seconds start: the second probe shows that they run.
async function tryAgain() {
  await p.evaluate(`performance.clearResourceTimings()`);
  await pop.press('Try again');
  await p.waitFor(`performance.getEntriesByType('resource').filter((e) => e.name.endsWith('/health')).length >= 2`, { what: 'probes of the new wait' });
}
const sideways = () => p.evaluate(`document.documentElement.scrollWidth > innerWidth || ${DIALOG}.scrollWidth > ${DIALOG}.clientWidth`);

async function shot(name) {
  if (!process.env.SHOT) return;
  for (const scheme of ['light', 'dark']) {
    for (const w of [390, 1280]) {
      await media([{ name: 'prefers-color-scheme', value: scheme }]);
      await width(w);
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
      await writeFile(`${process.env.SHOT}-${name}-${w}-${scheme}.png`, Buffer.from(data, 'base64'));
    }
  }
  await media([]);
  await width(390);
}

async function open() {
  await p.goto(`${base}/__mock/blank`);
  await p.goto(`${base}/settings.html#claude`);
  await p.waitFor(`document.getElementById('f-claude-token-state')?.textContent.includes('9f3a')`, { what: 'settings' });
  // The pictures load with the page.
  await p.waitFor(`performance.getEntriesByType('resource').filter((e) => /\\/(holding|stashed|stuck)(-still)?\\.webp$/.test(e.name)).length === 3`, { what: 'pictures' });
}

async function saveToken() {
  await p.evaluate(`document.getElementById('f-claude-token').value = ''`);
  await p.type('#f-claude-token', TOKEN);
  await p.evaluate(`document.querySelector('[data-section="claude"] [type="submit"]').focus()`);
  await p.press('Enter');
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  pop = popup(p);
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`).catch(() => {});
  Object.assign(mock.state, {
    admin: true, auth: true, loginsServed: true, requests: [], settings: SETTINGS(), settingsFailure: null, checks: null, checkStatus: 0,
    restartDelayMs: 1200, restartMs: 2500, downFrom: 0, downUntil: 0, artDown: false, artDelayMs: 0, proxyChange: null, proxyWrong: false, backfill: null,
    update: null, updateMs: 1500, updateDelayMs: 0, updateAwayMs: 0, updateOutcome: { state: 'done', message: null }, updateEndsAt: 0, updateAwayFrom: 0, updateAwayUntil: 0, updateFailure: null,
    users: [{ provider: 'github', userId: '1', login: 'tester', name: null, role: 'admin', status: 'active', createdAt: '2026-12-01T10:00:00.000Z', isMe: true }],
  });
  await media([]);
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('it waits, says that Squirrel is back, closes, and gives the focus back with the result on the page', async () => {
  await open();
  mock.state.artDown = true; // like a server that restarts: no picture can be asked for now
  await saveToken();
  await pop.says(WAITING, 'This takes up to a minute. Your links are safe.');
  assert.deepEqual(await art(), ['/art/1/holding.webp', true]);
  assert.equal(await token(), '');
  assert.deepEqual(await p.evaluate(`[${DIALOG}.matches(':modal'), ${DIALOG}.querySelector('.actions').checkVisibility(), ${DIALOG}.querySelector('.restart-seconds').getAttribute('aria-hidden'), ${DIALOG}.querySelector('[role="status"] .restart-seconds')]`), [true, false, 'true', null]);
  await p.waitFor(`/^[1-9] s$/.test(${DIALOG}.querySelector('.restart-seconds').textContent)`, { what: 'seconds' });
  await pop.says('Squirrel is back', '', { timeout: 20000 });
  assert.deepEqual(await art(), ['/art/1/stashed.webp', true]);
  await pop.gone();
  await p.waitFor(`document.querySelector('[data-section="claude"] [data-result]').textContent.startsWith('Saved and restarted.')`, { what: 'result' });
  assert.equal(await p.evaluate(`document.activeElement === document.querySelector('[data-section="claude"] [type="submit"]')`), true);
});

test('Escape and a tap beside it do not close it while it waits', async () => {
  mock.state.restartMs = 3_600_000;
  await open();
  await saveToken();
  await pop.says(WAITING);
  for (const press of [1, 2, 3]) await p.press('Escape');
  for (const type of ['mousePressed', 'mouseReleased']) await browser.send('Input.dispatchMouseEvent', { type, x: 5, y: 5, button: 'left', clickCount: 1 }, p.sessionId);
  await new Promise((resolve) => { setTimeout(resolve, 300); });
  assert.equal(await p.evaluate(`${DIALOG}.matches(':modal')`), true);
  await p.evaluate(`${DIALOG}.close()`); // a browser that closes it anyway
  await p.waitFor(`${DIALOG}?.matches(':modal')`, { what: 'open again' });
});

test('not back in time: what to do, Try again waits once more and finds the server, also when it came back meanwhile', async () => {
  mock.state.restartDelayMs = 0;
  mock.state.restartMs = 3_600_000;
  await open();
  await saveToken();
  await pop.says(WAITING);
  await minuteIsOver();
  await pop.says('Squirrel is not back', 'On the server, run: systemctl status squirrel-web squirrel-worker.');
  assert.deepEqual(await art(), ['/art/1/stuck.webp', true]);
  assert.equal(await p.evaluate(`document.activeElement.textContent`), 'Try again');
  await shot('setting-lost');
  await tryAgain();
  await pop.says(WAITING);
  await minuteIsOver();
  await pop.says('Squirrel is not back');
  mock.state.downUntil = 0; // back before Try again is pressed
  await pop.press('Try again');
  await pop.says('Squirrel is back');
  await pop.gone();
  await p.waitFor(`document.querySelector('[data-section="claude"] [data-result]').textContent.startsWith('Saved and restarted.')`, { what: 'result' });
});

test('not back: Escape closes it then, and the text stays on the page', async () => {
  mock.state.restartDelayMs = 0;
  mock.state.restartMs = 3_600_000;
  await open();
  await saveToken();
  await pop.says(WAITING);
  await minuteIsOver();
  await pop.says('Squirrel is not back');
  await p.press('Escape');
  await pop.gone();
  assert.match(await token(), /^Saved, but the restart is not done after 60 seconds\./);
});

test('an expired session: the pop-up closes and the sign-in shows', async () => {
  await open();
  await saveToken();
  await pop.says(WAITING);
  mock.state.auth = false;
  await pop.gone({ timeout: 20000 });
  await p.waitFor(`document.querySelector('#banner .oauth') !== null`, { what: 'sign-in' });
});

test('a new public address keeps its hint in the pop-up', async () => {
  await open();
  await p.evaluate(`document.getElementById('address').open = true; document.getElementById('f-publicAddress').value = ''`);
  await p.type('#f-publicAddress', 'https://new.example.com');
  await p.evaluate(`document.querySelector('[data-section="address"] [type="submit"]').click()`);
  await pop.says(WAITING, 'If this page does not come back, open https://new.example.com.');
});

test('a new nginx address waits in the pop-up', async () => {
  await open();
  await p.evaluate(`document.getElementById('address').open = true; document.getElementById('f-proxyAddress').value = ''`);
  await p.type('#f-proxyAddress', '10.0.0.6');
  await p.evaluate(`document.querySelector('[data-section="nginx"] [type="submit"]').focus()`);
  await p.press('Enter');
  await pop.says(WAITING, 'comes back within 10 minutes');
  await pop.gone({ timeout: 20000 });
  await p.waitFor(`document.querySelector('[data-section="nginx"] [data-result]').textContent === '10.0.0.6 works.'`, { what: 'the new address works' });
  assert.equal(await p.evaluate(`document.activeElement === document.querySelector('[data-section="nginx"] [type="submit"]')`), true);
});

test('320 px: nothing scrolls sideways, waiting and not back', async () => {
  mock.state.restartDelayMs = 0;
  mock.state.restartMs = 3_600_000;
  await open();
  await width(320);
  await saveToken();
  await pop.says(WAITING);
  assert.equal(await sideways(), false);
  await minuteIsOver();
  await pop.says('Squirrel is not back');
  assert.equal(await sideways(), false);
});

test('reduced motion shows the still pictures', async () => {
  await media([{ name: 'prefers-reduced-motion', value: 'reduce' }]);
  await open();
  await saveToken();
  await pop.says(WAITING);
  assert.deepEqual(await art(), ['/art/1/holding-still.webp', true]);
  await pop.says('Squirrel is back', '', { timeout: 20000 });
  assert.deepEqual(await art(), ['/art/1/stashed-still.webp', true]);
});

test('without a picture the words are enough', async () => {
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`navigator.serviceWorker.getRegistrations().then((all) => Promise.all(all.map((r) => r.unregister()))).then(() => caches.delete('squirrel-art-1'))`);
  await browser.send('Network.enable', {}, p.sessionId);
  await browser.send('Network.clearBrowserCache', {}, p.sessionId);
  mock.state.artDown = true;
  await p.goto(`${base}/settings.html#claude`);
  await p.waitFor(`document.getElementById('f-claude-token-state')?.textContent.includes('9f3a')`, { what: 'settings' });
  await saveToken();
  await pop.says(WAITING);
  assert.equal(await art(), null);
  await pop.gone({ timeout: 20000 });
});

test('turning off a login app opens it', async () => {
  mock.state.settings['microsoft.clientId'] = { source: 'stored', isSet: true, value: '00000000-0000-0000-0000-000000000000', updatedAt: '2026-12-01T10:00:00.000Z' };
  mock.state.settings['microsoft.clientSecret'] = { source: 'stored', isSet: true, updatedAt: '2026-12-01T10:00:00.000Z' };
  await open();
  await p.evaluate(`document.getElementById('logins').open = true`);
  await p.waitFor(`document.querySelector('[aria-label="Change app of Microsoft"]') !== null`, { what: 'Change app' });
  await p.evaluate(`document.querySelector('[aria-label="Change app of Microsoft"]').click()`);
  await p.evaluate(`[...document.querySelectorAll('#app-aad button')].find((b) => b.textContent === 'Turn off').click()`);
  await p.evaluate(`document.querySelector('#turn-off-dialog button[value="off"]').click()`);
  await pop.says(WAITING);
  await pop.gone({ timeout: 20000 });
});

const update = () => ({ current: '0.23.0', latest: '0.24.0', available: true, notesUrl: 'https://github.com/droosma/squirrel/releases/tag/v0.24.0', state: 'idle', from: null, to: null, message: null });

async function startTheUpdate() {
  await p.goto(`${base}/__mock/blank`);
  await p.goto(`${base}/settings.html#version`);
  await p.waitFor(`document.getElementById('version-state').textContent === 'Version 0.24.0 is ready'`, { what: 'update' });
  await p.waitFor(`performance.getEntriesByType('resource').filter((e) => /\\/(holding|stashed|stuck)\\.webp$/.test(e.name)).length === 3`, { what: 'pictures' });
  await p.evaluate(`document.getElementById('update-now').click()`);
  await p.evaluate(`document.querySelector('#update-dialog button[value="update"]').click()`);
}

test('an update: waiting, back and not back', async () => {
  Object.assign(mock.state, { update: update(), updateMs: 8000, updateOutcome: { state: 'failed', message: 'The new version did not start. The old one runs again.' } });
  await startTheUpdate();
  await pop.says('Updating Squirrel', 'Version 0.24.0. This takes up to a minute.');
  await shot('update-waiting');
  await pop.says('Squirrel was not updated', 'Squirrel still runs 0.23.0. The new version did not start.', { timeout: 20000 });
  await shot('update-lost');
  await pop.press('Close');
  await pop.gone();
});

test('an update that ends well says that Squirrel is back', async () => {
  Object.assign(mock.state, { update: update(), updateMs: 4000 });
  await startTheUpdate();
  await pop.says('Squirrel is back', '', { timeout: 20000 });
  await shot('update-back');
});

test('a picture that loads after the pop-up opened shows in it', async () => {
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`navigator.serviceWorker.getRegistrations().then((all) => Promise.all(all.map((r) => r.unregister()))).then(() => caches.delete('squirrel-art-1'))`);
  await browser.send('Network.enable', {}, p.sessionId);
  await browser.send('Network.clearBrowserCache', {}, p.sessionId);
  Object.assign(mock.state, { artDelayMs: 3000, restartMs: 3_600_000 });
  await p.evaluate(`location.assign('/settings.html#claude')`); // goto would wait for the pictures
  await p.waitFor(`document.getElementById('f-claude-token-state')?.textContent.includes('9f3a')`, { what: 'settings' });
  await saveToken();
  await pop.says(WAITING);
  assert.equal(await art(), null);
  await p.waitFor(`${DIALOG}.querySelector('img')?.naturalWidth > 0`, { what: 'late picture' });
  assert.deepEqual(await art(), ['/art/1/holding.webp', true]);
});

test('shots of a saved setting: waiting and back', async () => {
  mock.state.restartMs = 8000;
  await open();
  await saveToken();
  await pop.says(WAITING);
  await shot('setting-waiting');
  await pop.says('Squirrel is back', '', { timeout: 20000 });
  await shot('setting-back');
});

const APP = '00000000-0000-0000-0000-000000000000';

async function changeTheMicrosoftApp(secret) {
  await open();
  await p.evaluate(`document.getElementById('logins').open = true`);
  await p.waitFor(`document.querySelector('[aria-label="Change app of Microsoft"]') !== null`, { what: 'Change app' });
  await p.evaluate(`document.querySelector('[aria-label="Change app of Microsoft"]').click()`);
  await p.type('#app-aad input[type="password"]', secret);
  await p.evaluate(`document.querySelector('#app-aad [type="submit"]').click()`);
}

const watchForBack = () => p.evaluate(`new MutationObserver(() => { if (document.body.textContent.includes('Squirrel is back')) sessionStorage.setItem('said-back', '1'); }).observe(document.body, { subtree: true, childList: true, characterData: true })`);

test('the first set-up of a login app opens it, and goes to Microsoft without the second of "is back"', async () => {
  await open();
  await p.evaluate(`sessionStorage.clear(); document.getElementById('logins').open = true`);
  await p.waitFor(`document.querySelector('[aria-label="Set up at Microsoft"]') !== null`, { what: 'Set up' });
  await p.evaluate(`document.querySelector('[aria-label="Set up at Microsoft"]').click()`);
  await p.type('#f-microsoft-clientId', APP);
  await p.type('#f-microsoft-clientSecret', 'test-only-client-secret');
  await p.evaluate(`document.querySelector('#app-aad [type="submit"]').click()`);
  await pop.says(WAITING);
  await watchForBack();
  await p.waitFor(`document.getElementById('login-row-result')?.textContent.includes('Microsoft') || document.getElementById('logins-result')?.textContent.includes('Microsoft')`, { what: 'at Microsoft and back', timeout: 20000 });
  assert.equal(await p.evaluate(`sessionStorage.getItem('said-back')`), null);
});

test('changing a login app opens it, says that Squirrel is back, and stays on the page', async () => {
  mock.state.settings['microsoft.clientId'] = { source: 'stored', isSet: true, value: APP, updatedAt: '2026-12-01T10:00:00.000Z' };
  mock.state.settings['microsoft.clientSecret'] = { source: 'stored', isSet: true, updatedAt: '2026-12-01T10:00:00.000Z' };
  await changeTheMicrosoftApp('test-only-client-secret');
  await pop.says(WAITING);
  await pop.says('Squirrel is back', '', { timeout: 20000 });
  await pop.gone();
  await p.waitFor(`document.querySelector('#app-aad [data-result]').textContent.includes('Saved and restarted.')`, { what: 'result' });
});

test('the wrong kind of accounts, changed after the return from Microsoft, opens it', async () => {
  mock.state.settings['microsoft.clientId'] = { source: 'stored', isSet: true, value: APP, updatedAt: '2026-12-01T10:00:00.000Z' };
  mock.state.settings['microsoft.clientSecret'] = { source: 'stored', isSet: true, updatedAt: '2026-12-01T10:00:00.000Z' };
  await p.goto(`${base}/__mock/blank`);
  await p.evaluate(`sessionStorage.setItem('squirrel.adding-login', JSON.stringify({ user: 'github:1', provider: 'aad' }))`);
  await p.evaluate(`location.assign('/settings.html?login=failed&signin=microsoft-personal#logins')`);
  await pop.says(WAITING, 'This takes up to a minute.');
});
