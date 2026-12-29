// The card "Obsidian in OneDrive" of the Settings page (#1019) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the screenshot of each state at 390 px and 1280 px, light and dark.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const connection = (extra = {}) => ({ account: 'name@example.com', folder: 'Apps/Squirrel', written: 318, waiting: 0, lastSyncedAt: new Date().toISOString(), trouble: null, ...extra });
const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const shows = (expression, what) => p.waitFor(expression, { what, timeout: 15000 });
const text = (id) => p.evaluate(`document.getElementById('${id}').textContent`);
const says = (id, part) => shows(`document.getElementById('${id}').textContent.includes(${JSON.stringify(part)})`, part);
const visible = (id) => p.evaluate(`document.getElementById('${id}').checkVisibility()`);
const click = (id) => p.evaluate(`document.getElementById('${id}').click()`);
const focused = () => p.evaluate(`document.activeElement.id`);
const calls = () => mock.state.requests.filter((r) => r.path.startsWith('/api/settings/onedrive') && r.method !== 'GET').map((r) => `${r.method} ${r.path.slice('/api/settings/onedrive'.length)}`);
const buttons = () => p.evaluate(`[...document.querySelectorAll('#onedrive .actions button')].filter((b) => b.checkVisibility()).map((b) => b.textContent)`);
const enter = async (id) => {
  await p.evaluate(`document.getElementById('${id}').focus()`);
  await p.press('Enter');
};

async function open() {
  await p.goto(`${base}/__mock/blank`);
  await p.goto(`${base}/settings.html#onedrive`);
  await shows(`document.getElementById('onedrive').checkVisibility()`, 'card');
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  Object.assign(mock.state, { admin: false, offline: false, requests: [], users: [], settings: {}, loginsServed: true });
  Object.assign(mock.state.oneDrive, { available: true, connection: null, signIn: null, answer: 'waiting', failure: null, unreachable: false, syncs: 0, failWith: null, failReads: 0 });
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('a user without the admin role connects with the keyboard, sees the state and disconnects', async () => {
  await p.goto(`${base}/topics.html`);
  await shows(`document.getElementById('settings-link') !== null`, 'the Settings link of a user');
  await open();
  assert.equal(await text('settings-status'), '');
  for (const id of ['users', 'move', 'version', 'claude']) assert.equal(await visible(id), false, id);
  assert.match(await text('onedrive-intro'), /only its own folder/);
  assert.deepEqual(await buttons(), ['Connect OneDrive']);

  await enter('onedrive-connect');
  await says('onedrive-waiting', 'Waiting for Microsoft...');
  assert.equal(await focused(), 'onedrive-heading');
  assert.equal(await p.evaluate(`document.getElementById('onedrive-code').getAttribute('aria-hidden')`), 'true');
  assert.equal(await text('onedrive-code'), 'ABCD-EFGH');
  assert.equal(await text('onedrive-code-spelled'), 'Code: A B C D dash E F G H');
  assert.equal(await p.evaluate(`document.getElementById('onedrive-open').href`), 'https://www.microsoft.com/link');
  await p.evaluate(`navigator.clipboard.writeText = (value) => { window.copied = value; return Promise.resolve(); }`);
  await enter('onedrive-copy');
  await says('onedrive-copied', 'Copied');
  assert.equal(await p.evaluate(`window.copied`), 'ABCD-EFGH');
  assert.equal(await p.evaluate(`document.getElementById('onedrive-copy').getAttribute('aria-label')`), 'Copy the code');
  assert.deepEqual(await p.evaluate(`(() => { const r = document.getElementById('onedrive-copy').getBoundingClientRect(); const c = document.getElementById('onedrive-code').getBoundingClientRect(); return [r.width, r.height, r.left >= c.right, r.top < c.bottom && r.bottom > c.top]; })()`), [44, 44, true, true]);
  const icon = () => p.evaluate(`document.querySelector('#onedrive-copy rect') !== null`);
  assert.equal(await icon(), false, 'a check mark');
  await shows(`document.querySelector('#onedrive-copy rect') !== null && document.getElementById('onedrive-copied').textContent === ''`, 'the copy icon is back');

  mock.state.oneDrive.answer = 'done';
  await says('onedrive-notes', 'Writing your first notes');
  assert.equal(await text('onedrive-account'), 'name@example.com');
  assert.equal(await text('onedrive-waiting'), '');
  Object.assign(mock.state.oneDrive.connection, { folder: 'Apps/Squirrel', written: 120, waiting: 198 });
  await says('onedrive-notes', 'Writing: 120 of 318');
  assert.equal(await text('onedrive-folder'), 'Apps/Squirrel');
  Object.assign(mock.state.oneDrive.connection, { written: 318, waiting: 0, lastSyncedAt: new Date().toISOString() });
  await says('onedrive-notes', '318 notes, up to date since');

  await enter('onedrive-write');
  await says('onedrive-result', 'Squirrel writes your notes now.');
  assert.equal(await focused(), 'onedrive-write');

  await enter('onedrive-disconnect');
  await shows(`document.getElementById('disconnect-dialog').open`, 'question');
  assert.match(await text('disconnect-question'), /notes stay/);
  await p.evaluate(`document.querySelector('#disconnect-dialog button[value="cancel"]').click()`);
  await shows(`!document.getElementById('disconnect-dialog').open`, 'closed');
  assert.deepEqual(calls(), ['POST /connect', 'POST /sync']);
  await enter('onedrive-disconnect');
  await p.evaluate(`document.querySelector('#disconnect-dialog button[value="disconnect"]').click()`);
  await says('onedrive-result', 'The notes stay there.');
  assert.deepEqual(await buttons(), ['Connect OneDrive']);
  assert.equal(await focused(), 'onedrive-heading');
  assert.deepEqual(calls(), ['POST /connect', 'POST /sync', 'DELETE ']);
});

test('a click on the code selects the code only, so a copy by hand is right', async () => {
  await open();
  await click('onedrive-connect');
  await says('onedrive-waiting', 'Waiting');
  const { x, y } = await p.evaluate(`(() => { const e = document.getElementById('onedrive-code'); e.scrollIntoView({ block: 'center' }); const r = e.getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; })()`);
  for (const type of ['mousePressed', 'mouseReleased']) await browser.send('Input.dispatchMouseEvent', { type, x, y, button: 'left', clickCount: 1 }, p.sessionId);
  assert.equal(await p.evaluate(`getSelection().toString()`), 'ABCD-EFGH');
});

test('without a clipboard, as over plain http, Copy says to select the code', async () => {
  await open();
  await click('onedrive-connect');
  await says('onedrive-waiting', 'Waiting');
  await p.evaluate(`Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true })`);
  await click('onedrive-copy');
  await says('onedrive-copied', 'Select and copy it');
  assert.equal(await p.evaluate(`getSelection().toString()`), 'ABCD-EFGH');
});

test('Try again reads once and keeps its failure, and a failed read after Disconnect is not hidden', async () => {
  mock.state.admin = true;
  mock.state.oneDrive.failReads = 1;
  await open();
  await says('onedrive-result', 'Could not load the state of OneDrive.');
  mock.state.oneDrive.failReads = 1;
  mock.state.requests = [];
  await enter('onedrive-retry');
  await shows(`!document.getElementById('onedrive-retry').disabled && document.getElementById('onedrive-result').textContent !== ''`, 'answer');
  assert.match(await text('onedrive-result'), /Could not load/);
  assert.equal(await visible('onedrive-connect'), false);
  assert.equal(await focused(), 'onedrive-retry');
  assert.equal(mock.state.requests.filter((r) => r.path === '/api/settings/onedrive').length, 1);

  await enter('onedrive-retry');
  await shows(`document.getElementById('onedrive-connect').checkVisibility()`, 'loaded');
  assert.equal(await text('onedrive-result'), '');

  mock.state.oneDrive.connection = connection();
  await open();
  await shows(`document.getElementById('onedrive-disconnect').checkVisibility()`, 'connected');
  mock.state.oneDrive.failReads = 1;
  await click('onedrive-disconnect');
  await p.evaluate(`document.querySelector('#disconnect-dialog button[value="disconnect"]').click()`);
  await says('onedrive-result', 'Could not load the state of OneDrive.');
  assert.equal(await visible('onedrive-retry'), true);
});

test('a user whose second try shows there is no OneDrive is told only an admin can open this', async () => {
  mock.state.loginsServed = false; // else the section How you sign in is there for this user
  for (const gone of [{ available: false }, { failWith: 404 }]) {
    Object.assign(mock.state.oneDrive, { available: true, failWith: null });
    await open();
    await shows(`document.getElementById('settings-link') !== null && document.getElementById('onedrive-connect').checkVisibility()`, 'loaded');
    mock.state.offline = true;
    await click('onedrive-connect');
    await says('onedrive-result', 'You are offline.');
    assert.equal(await text('settings-status'), '');
    mock.state.offline = false;
    Object.assign(mock.state.oneDrive, gone);
    await click('onedrive-retry');
    await says('settings-status', 'Only an admin can open this');
    assert.equal(await visible('onedrive'), false);
    assert.equal(await p.evaluate(`document.getElementById('settings-link')`), null);
  }
});

test('a code that ran out says to connect again, and a refused sign-in too', async () => {
  for (const [answer, words] of [['expired', 'The code ran out.'], ['refused', 'refused at Microsoft']]) {
    mock.state.oneDrive.answer = 'waiting';
    await open();
    await click('onedrive-connect');
    await says('onedrive-waiting', 'Waiting');
    mock.state.oneDrive.answer = answer;
    await says('onedrive-trouble', words);
    assert.match(await text('onedrive-advice'), /[Cc]onnect/);
    assert.equal(await visible('onedrive-signin'), false);
    assert.deepEqual(await buttons(), ['Connect OneDrive']);
  }
});

test('each trouble of a connection says what to do and offers what helps', async () => {
  const cases = {
    'signed-out': [/Connect again and sign in/, ['Connect again', 'Disconnect']],
    refused: [/Connect again and sign in/, ['Connect again', 'Disconnect']],
    full: [/get more storage/, ['Write now', 'Disconnect']],
    busy: [/Look again later/, ['Write now', 'Disconnect']],
    'out-of-reach': [/Look again later/, ['Write now', 'Disconnect']],
  };
  for (const [trouble, [advice, offered]] of Object.entries(cases)) {
    mock.state.oneDrive.connection = connection({ trouble, written: 120, waiting: 198 });
    await open();
    await shows(`document.getElementById('onedrive-trouble').textContent !== ''`, trouble);
    assert.match(await text('onedrive-advice'), advice, trouble);
    assert.equal(await text('onedrive-notes'), '120 of 318 notes written', trouble);
    assert.deepEqual(await buttons(), offered, trouble);
  }
});

test('Microsoft out of reach at the start, and offline, say so and keep the card', async () => {
  mock.state.oneDrive.unreachable = true;
  await open();
  await click('onedrive-connect');
  await says('onedrive-result', 'Microsoft cannot be reached. Try again later.');

  mock.state.oneDrive.unreachable = false;
  mock.state.offline = true;
  await click('onedrive-connect');
  await says('onedrive-result', 'You are offline.');
  assert.deepEqual(await buttons(), ['Connect OneDrive', 'Try again']);

  mock.state.offline = false;
  await click('onedrive-retry');
  await shows(`document.getElementById('onedrive-result').textContent === '' && !document.getElementById('onedrive-retry').checkVisibility()`, 'back');
});

test('offline while the code waits keeps the code and goes on when the server is back', async () => {
  await open();
  await click('onedrive-connect');
  await says('onedrive-waiting', 'Waiting');
  mock.state.offline = true;
  await says('onedrive-result', 'You are offline.');
  assert.equal(await visible('onedrive-signin'), true);
  mock.state.offline = false;
  mock.state.oneDrive.answer = 'done';
  await says('onedrive-account', 'name@example.com');
  assert.equal(await text('onedrive-result'), '');
});

test('a host without OneDrive shows no card, and a first read that fails offers another try', async () => {
  mock.state.admin = true;
  mock.state.oneDrive.failWith = 404;
  await p.goto(`${base}/settings.html`);
  await shows(`!document.querySelector('form[data-section="claude"]').hidden`, 'settings');
  assert.equal(await visible('onedrive'), false);

  mock.state.oneDrive.failWith = 500;
  await open();
  await says('onedrive-result', 'Could not load the state of OneDrive. Try again later.');
  mock.state.oneDrive.failWith = null;
  await click('onedrive-retry');
  await shows(`document.getElementById('onedrive-connect').checkVisibility()`, 'loaded');
});

test('Write now on a connection that stopped meanwhile shows why and offers to connect again', async () => {
  mock.state.oneDrive.connection = connection();
  await open();
  mock.state.oneDrive.connection.trouble = 'signed-out';
  await click('onedrive-write');
  await says('onedrive-result', 'Connect OneDrive again first.');
  assert.deepEqual(await buttons(), ['Connect again', 'Disconnect']);
});

test('without a client id a user sees nothing, and an admin one line with the guide', async () => {
  mock.state.loginsServed = false;
  mock.state.oneDrive.available = false;
  await p.goto(`${base}/settings.html`);
  await says('settings-status', 'Only an admin can open this');
  assert.equal(await visible('onedrive'), false);
  assert.equal(await p.evaluate(`document.getElementById('settings-link')`), null);

  mock.state.admin = true;
  await open();
  assert.match(await p.evaluate(`document.getElementById('onedrive-guide').href`), /deploy\/proxmox\/README\.md#onedrive$/);
  assert.equal(await visible('onedrive-unavailable'), true);
  for (const id of ['onedrive-intro', 'onedrive-connected', 'onedrive-help', 'onedrive-connect']) assert.equal(await visible(id), false, id);
});

test('proof shots of each state at 390 px and 1280 px, by day and by night; nothing scrolls sideways', async () => {
  const signIn = { userCode: 'ABCD-EFGH', address: 'https://www.microsoft.com/link', expiresAt: '2030-01-01T00:00:00.000Z' };
  const states = {
    'not-connected': {},
    'signing-in': { signIn },
    connected: { connection: connection() },
    writing: { connection: connection({ written: 120, waiting: 198 }) },
    'signed-out': { connection: connection({ trouble: 'signed-out' }) },
    full: { connection: connection({ written: 120, waiting: 198, trouble: 'full' }) },
    busy: { connection: connection({ trouble: 'out-of-reach' }) },
    'code-ran-out': { failure: 'sign-in-expired' },
    'admin-without-id': { available: false },
  };
  for (const [name, drive] of Object.entries(states)) {
    mock.state.admin = name === 'admin-without-id';
    Object.assign(mock.state.oneDrive, { available: true, connection: null, signIn: null, failure: null, ...drive });
    for (const w of [390, 1280]) {
      await width(w);
      await open();
      assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= ${w}`), true, `${name} ${w}`);
      if (!process.env.SHOT) continue;
      for (const scheme of ['light', 'dark']) {
        await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] }, p.sessionId);
        const { x, y, width: wide, height } = await p.evaluate(`(() => { const r = document.getElementById('onedrive').getBoundingClientRect(); return { x: r.x + scrollX, y: r.y + scrollY, width: r.width, height: r.height }; })()`);
        const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true, clip: { x: x - 8, y: y - 8, width: wide + 16, height: height + 24, scale: 1 } }, p.sessionId);
        await writeFile(`${process.env.SHOT}-${name}-${w}-${scheme}.png`, Buffer.from(data, 'base64'));
      }
      await browser.send('Emulation.setEmulatedMedia', { features: [] }, p.sessionId);
    }
  }
});
