// The section Version of the Settings page (#879, capture contract v20) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the screenshots, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';
import { popup } from './restart-popup.mjs';

let mock;
let base;
let browser;
let p;

const NOTES = 'https://github.com/droosma/squirrel/releases/tag/v0.24.0';
const update = (extra = {}) => ({ current: '0.23.0', latest: '0.24.0', available: true, notesUrl: NOTES, state: 'idle', from: null, to: null, message: null, ...extra });
const UP_TO_DATE = () => update({ latest: '0.23.0', available: false });
const FAILED = () => update({ state: 'failed', from: '0.23.0', to: '0.24.0', message: 'The backup failed: the disk is full.' });

const state = () => p.evaluate(`document.getElementById('version-state').textContent`);
const says = (words, timeout = 15000) => p.waitFor(`document.getElementById('version-state').textContent === ${JSON.stringify(words)}`, { what: words, timeout });
const visible = (id) => p.evaluate(`document.getElementById('${id}').checkVisibility()`);
const focused = () => p.evaluate(`document.activeElement.id`);
const posts = () => mock.state.requests.filter((r) => r.method === 'POST' && r.path === '/api/update').length;
const open = async () => {
  await p.goto(`${base}/__mock/blank`);
  await p.goto(`${base}/settings.html#version`);
  await p.waitFor(`document.querySelectorAll('#user-list li').length > 0`, { what: 'users' });
};
const openDialog = () => p.evaluate(`document.getElementById('update-now').click()`);
const confirm = () => p.evaluate(`document.querySelector('#update-dialog button[value="update"]').click()`);
const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const scheme = (value) => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value }] }, p.sessionId);

/** The section by day and by night at 390 and 1280 px: nothing scrolls sideways, each control is 44 px high. */
async function look(name) {
  for (const colour of ['light', 'dark']) {
    await scheme(colour);
    for (const w of [1280, 390]) {
      await width(w);
      assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= ${w}`), true, `${name} ${w}`);
      assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#version a, #version button')].filter((e) => e.checkVisibility() && e.getBoundingClientRect().height < 44).map((e) => e.id)`), []);
      if (!process.env.SHOT) continue;
      const clip = await p.evaluate(`(() => { const r = document.getElementById('version').getBoundingClientRect(); return { x: 0, y: r.top + scrollY - 8, width: innerWidth, height: r.height + 24, scale: 1 }; })()`);
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png', clip, captureBeyondViewport: true }, p.sessionId);
      await writeFile(`${process.env.SHOT}-${name}-${w}-${colour}.png`, Buffer.from(data, 'base64'));
    }
  }
  await scheme('light');
  await width(390);
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  await p.goto(`${base}/__mock/blank`).catch(() => {});
  Object.assign(mock.state, {
    loginsServed: true,
    admin: true, auth: true, requests: [], update: update(), updateMs: 1500, updateDelayMs: 0, updateAwayMs: 0,
    updateOutcome: { state: 'done', message: null }, updateEndsAt: 0, updateAwayFrom: 0, updateAwayUntil: 0, updateFailure: null,
    users: [{ provider: 'github', userId: '1', login: 'tester', name: null, role: 'admin', status: 'active', createdAt: '2026-12-01T10:00:00.000Z', isMe: true }],
  });
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the section is first and says "up to date" without a button', async () => {
  mock.state.update = UP_TO_DATE();
  await open();
  await says('Squirrel 0.23.0 is up to date');
  assert.equal(await p.evaluate(`document.querySelector('#server details').id`), 'version');
  assert.equal(await visible('update-now'), false);
  await look('up-to-date');
});

test('a newer release shows the link "What is new" and the button', async () => {
  await open();
  await says('Version 0.24.0 is ready');
  assert.equal(await p.evaluate(`document.getElementById('version-notes').href`), NOTES);
  assert.equal(await visible('update-now'), true);
  await look('ready');
});

test('without GitHub it says that it could not check, without a button', async () => {
  mock.state.update = update({ latest: null, available: false, notesUrl: null });
  await open();
  await says('Could not check for a new version');
  assert.equal(await visible('update-now'), false);
});

test('a server without the route, or not installed from a release, and a user who is no admin get no section', async () => {
  for (const change of [{ update: null }, { update: update({ current: null }) }]) {
    Object.assign(mock.state, change, { requests: [] });
    await open();
    await p.waitFor(`document.getElementById('settings-link') !== null`);
    assert.ok(mock.state.requests.some((r) => r.path === '/api/update'));
    assert.equal(await visible('version'), false);
  }
  Object.assign(mock.state, { update: update(), admin: false, requests: [] });
  mock.state.oneDrive.available = false;
  mock.state.loginsServed = false; // else the user has How you sign in
  await p.goto(`${base}/settings.html`);
  await p.waitFor(`document.getElementById('settings-status').textContent === 'Only an admin can open this'`);
  assert.equal(await visible('version'), false);
  assert.ok(!mock.state.requests.some((r) => r.path === '/api/update'));
});

test('keyboard only: the button asks first; Cancel and Escape send nothing and give the focus back', async () => {
  await open();
  await says('Version 0.24.0 is ready');
  await p.evaluate(`document.getElementById('update-now').focus()`);
  for (const close of ['Enter', 'Escape']) { // Enter is on Cancel, which has the focus
    await p.press('Enter');
    await p.waitFor(`document.getElementById('update-dialog').open`);
    assert.equal(await p.evaluate(`document.getElementById('update-question').textContent`),
      'Squirrel stops for about half a minute. It waits for running work and makes a backup first.');
    await p.press(close);
    await p.waitFor(`!document.getElementById('update-dialog').open`);
    assert.equal(await focused(), 'update-now');
  }
  assert.equal(posts(), 0);
  await p.press('Enter');
  await p.waitFor(`document.getElementById('update-dialog').open`);
  await p.evaluate(`document.querySelector('#update-dialog button[value="update"]').focus()`);
  await p.press('Enter');
  await says('Updating\u2026');
  await popup(p).says('Updating Squirrel', 'Version 0.24.0.');
  assert.equal(posts(), 1);
  await says('Updated to 0.24.0');
  await popup(p).gone();
  assert.equal(await focused(), 'version-heading');
});

test('the server is away for 20 seconds: "Updating..." stays, then the result shows and the page loads again', async () => {
  Object.assign(mock.state, { updateMs: 4600, updateDelayMs: 500, updateAwayMs: 4000 });
  await open();
  await says('Version 0.24.0 is ready');
  await p.speedUp(5);
  await p.evaluate(`(() => { window.seen = new Set(); new MutationObserver(() => window.seen.add(document.querySelector('main').innerText)).observe(document.querySelector('main'), { subtree: true, childList: true, characterData: true, attributes: true }); })()`);
  await openDialog();
  await confirm();
  await says('Updating\u2026');
  await look('updating');
  await new Promise((resolve) => { setTimeout(resolve, 2400); });
  assert.equal(await state(), 'Updating\u2026');
  assert.equal(await visible('banner'), false);
  await says('Updated to 0.24.0', 30000);
  assert.deepEqual(await p.evaluate(`[...window.seen].filter((t) => /did not work|Could not|offline|not answered/.test(t))`), []);
  await says('Squirrel 0.24.0 is up to date');
  assert.equal(await p.evaluate(`window.seen`), undefined, 'the page loaded again');
});

test('a failed update says that the old release still runs, with the line of the server', async () => {
  mock.state.updateOutcome = { state: 'failed', message: 'The backup failed: the disk is full.' };
  await open();
  await says('Version 0.24.0 is ready');
  await openDialog();
  await confirm();
  await popup(p).says('Squirrel was not updated', 'Squirrel still runs 0.23.0. The backup failed: the disk is full. On the server, run: systemctl status');
  assert.deepEqual(await p.evaluate(`[[...document.querySelectorAll('dialog.restart-dialog button')].filter((b) => b.checkVisibility()).map((b) => b.textContent), document.activeElement.textContent]`), [['Close'], 'Close']);
  await popup(p).press('Close');
  await popup(p).gone();
  assert.equal(posts(), 1);
  await says('The update did not work. Squirrel still runs 0.23.0.');
  assert.equal(await p.evaluate(`document.getElementById('version-reason').textContent`), 'The backup failed: the disk is full.');
  assert.equal(await visible('update-now'), true);
  await look('failed');
});

test('a failed update of earlier still shows when the page opens', async () => {
  mock.state.update = FAILED();
  await open();
  await says('The update did not work. Squirrel still runs 0.23.0.');
});

test('a second admin sees the update that already runs', async () => {
  await open();
  await says('Version 0.24.0 is ready');
  Object.assign(mock.state.update, { state: 'running', from: '0.23.0', to: '0.24.0' }); // the first admin pressed
  mock.state.updateEndsAt = Date.now() + 4000;
  await openDialog();
  await confirm();
  await says('Updating\u2026');
  await says('Updated to 0.24.0');

  Object.assign(mock.state, { update: update({ state: 'running' }), updateEndsAt: 0, requests: [] });
  await open();
  await says('Updating\u2026');
  assert.equal(posts(), 0);
});

test('401 after the restart leads to the sign-in', async () => {
  mock.state.updateMs = 60000;
  await open();
  await says('Version 0.24.0 is ready');
  await openDialog();
  await confirm();
  await says('Updating\u2026');
  mock.state.auth = false;
  await p.waitFor(`document.querySelector('#banner .oauth') !== null`, { what: 'sign-in', timeout: 15000 });
  assert.equal(await visible('version'), false);
});

test('a first read that fails says that it could not check', async () => {
  mock.state.updateFailure = ['GET', 500, { error: 'server-error', message: 'Test failure.' }];
  await open();
  await says('Could not check for a new version');
  assert.equal(await p.evaluate(`document.querySelector('#version .row-state').textContent`), 'Could not check');
  assert.equal(await visible('update-now'), false);
});

test('a refused update says why; a release that is no longer newer shows as up to date', async () => {
  await open();
  await says('Version 0.24.0 is ready');
  mock.state.updateFailure = ['POST', 503, { error: 'not-supported', message: 'This server cannot update itself from the app.' }];
  await openDialog();
  await confirm();
  await p.waitFor(`document.getElementById('version-reason').textContent === 'This server cannot update itself from the app.'`);
  assert.equal(await state(), 'Version 0.24.0 is ready');
  Object.assign(mock.state.update, { latest: '0.23.0', available: false });
  await p.evaluate(`document.getElementById('update-now').focus()`);
  await openDialog();
  await confirm();
  await says('Squirrel 0.23.0 is up to date');
  assert.equal(await visible('update-now'), false);
  assert.equal(await focused(), 'version-heading');
});

test('after 5 minutes without an answer the page stops asking and says so', async () => {
  Object.assign(mock.state, { updateMs: 600000, updateAwayMs: 600000 });
  await open();
  await says('Version 0.24.0 is ready');
  // The clock and the waits of the page run 100 times as fast: 5 minutes of asking take 3 seconds.
  await p.speedUp(100);
  await openDialog();
  await confirm();
  await popup(p).says('Squirrel is not back', 'The server has not answered for 5 minutes.', { timeout: 60000 });
  await popup(p).press('Try again');
  await popup(p).says('Updating Squirrel');
  await popup(p).says('Squirrel is not back', 'The server has not answered for 5 minutes.', { timeout: 60000 });
  await popup(p).press('Close');
  await says('The server has not answered for 5 minutes. Load this page again later.');
  assert.equal(await p.evaluate(`document.querySelector('#version .row-state.marked').textContent`), 'No answer');
});

test('an admin who loses the role during the update gets the refusal', async () => {
  mock.state.oneDrive.available = false;
  mock.state.loginsServed = false; // else the user still has How you sign in
  mock.state.updateMs = 60000;
  await open();
  await says('Version 0.24.0 is ready');
  await openDialog();
  await confirm();
  await says('Updating\u2026');
  mock.state.admin = false;
  await p.waitFor(`document.getElementById('settings-status').textContent === 'Only an admin can open this'`, { timeout: 15000 });
  assert.equal(await visible('version'), false);
});
