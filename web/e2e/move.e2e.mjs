// Move to another server (#883): the export in Settings and the import on the setup page, in headless Chromium against the
// mock API. No real secret. Run: cd web && npm run e2e. SHOT=<path prefix> also writes the screenshots, by day and by night.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

const KEY = 'test-setup-key';
const PASSWORD = 'test-only password';
const SETTINGS = () => ({ publicAddress: { source: 'server', isSet: true, value: 'https://squirrel.example.com' } });

let mock;
let base;
let browser;
let p;
let folder;
let file;

const send = (method, params) => browser.send(method, params, p.sessionId);
const width = (w) => send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false });
const byId = (id) => `document.getElementById('${id}')`;
const text = (id) => p.evaluate(`${byId(id)}.textContent`);
const says = (expression, part, options) => p.waitFor(`${expression}.textContent.includes(${JSON.stringify(part)})`, { what: part, ...options });
const focused = () => p.evaluate(`document.activeElement.id`);
const writes = () => mock.state.requests.filter((r) => r.method !== 'GET').map((r) => [r.method, r.path]);
const fill = async (id, value) => {
  await p.evaluate(`${byId(id)}.value = ''`);
  await p.type(`#${id}`, value);
};
const clickSubmit = (selector) => p.evaluate(`document.querySelector('${selector} [type="submit"]').click()`);

/** Screenshots of one part of the page at 390 and 1280 px, by day and by night. Never scrolls sideways. */
async function shots(name, selector) {
  for (const scheme of ['light', 'dark']) {
    await send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }] });
    for (const w of [1280, 390]) {
      await width(w);
      assert.equal(await p.evaluate(`document.documentElement.scrollWidth > innerWidth`), false, `${name} at ${w}`);
      if (!process.env.SHOT) continue;
      await send('Page.bringToFront', {});
      const clip = await p.evaluate(`(() => { const r = document.querySelector('${selector}').getBoundingClientRect();
        return { x: 0, y: Math.max(0, r.top + scrollY - 12), width: innerWidth, height: r.height + 24, scale: 1 }; })()`);
      const { data } = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true, clip });
      await writeFile(`${process.env.SHOT}-${name}-${w}-${scheme === 'light' ? 'day' : 'night'}.png`, Buffer.from(data, 'base64'));
    }
  }
  await send('Emulation.setEmulatedMedia', { features: [] });
  await width(390);
}

/** Every visible control of the part is at least 44 px high (a radio through its label). */
const small = (selector) => p.evaluate(`[...document.querySelectorAll('${selector} :is(button, a, input:not([type="radio"]), .choices label)')]
  .filter((e) => e.checkVisibility() && e.getBoundingClientRect().height < 44).map((e) => e.id || e.textContent.trim())`);

before(async () => {
  folder = await mkdtemp(join(tmpdir(), 'squirrel-move-'));
  file = join(folder, 'squirrel-old.squirrel');
  await writeFile(file, 'the export');
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  Object.assign(mock.state, {
    admin: true, users: [{ provider: 'github', userId: '1', login: 'tester', name: null, role: 'admin', status: 'active', isMe: true }],
    settings: SETTINGS(), setup: null, exported: null, exportServed: true, exportMs: 1500, awayUntil: 0,
    exportOutcome: { state: 'ready', size: 12_300_000, message: null },
  });
  mock.state.requests.length = 0;
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
  await rm(folder, { recursive: true, force: true });
});

async function openSettings() {
  await p.goto(`${base}/__mock/blank`);
  await p.goto(`${base}/settings.html#move`);
  await p.waitFor(`!${byId('export-form')}.hidden || !${byId('export-download')}.hidden || ${byId('export-result')}.textContent !== ''`, { what: 'the state of the export' });
}

async function makeExport() {
  await fill('f-export-password', PASSWORD);
  await fill('f-export-repeat', PASSWORD);
  await p.press('Enter');
}

const result = byId('export-result');
const download = byId('export-download');
const ready = () => p.waitFor(`!${download}.hidden`, { what: 'download', timeout: 20000 });

test('a short or different password is said at the field, which gets the focus; nothing is sent', async () => {
  await openSettings();
  await fill('f-export-password', 'short');
  await p.press('Enter');
  await says(byId('f-export-password-wrong'), 'at least 12');
  assert.equal(await focused(), 'f-export-password');
  await fill('f-export-password', PASSWORD);
  await fill('f-export-repeat', `${PASSWORD}x`);
  await p.press('Enter');
  await says(byId('f-export-repeat-wrong'), 'differ');
  assert.equal(await focused(), 'f-export-repeat');
  assert.equal(await text('f-export-password-wrong'), '');
  assert.deepEqual(writes(), []);
});

test('an admin makes the file, waits for it and downloads it; then the form is back', async () => {
  await openSettings();
  await shots('export-empty', '#move');
  assert.deepEqual(await small('#move'), []);
  mock.state.exportMs = 60_000;
  await makeExport();
  await says(result, 'Making the file');
  assert.equal(await p.evaluate(`${byId('export-form')}.hidden`), true);
  assert.equal(await focused(), 'move-heading');
  assert.equal(await p.evaluate(`${result}.getAttribute('role')`), 'status');
  await shots('export-running', '#move');

  // A page that is opened again while it runs.
  await openSettings();
  await says(result, 'Making the file');
  assert.equal(await p.evaluate(`${byId('export-form')}.hidden`), true);
  mock.state.exported.readyAt = Date.now();
  await ready();
  assert.equal(await p.evaluate(`${download}.textContent`), 'Download (12 MB)');
  assert.deepEqual(await small('#move'), []);
  await shots('export-ready', '#move');

  await send('Browser.setDownloadBehavior', { behavior: 'allow', downloadPath: folder }).catch(() => {});
  await p.evaluate(`${download}.click()`);
  await p.waitFor(`!${byId('export-form')}.hidden`, { what: 'form again', timeout: 20000 });
  assert.equal(await p.evaluate(`${download}.hidden`), true);
  assert.ok(mock.state.requests.some((r) => r.path === '/api/export/file'));
  assert.equal(mock.state.exported, null);
});

test('a server that is away for 20 seconds while the file is made is no error', async () => {
  await openSettings();
  await p.speedUp(10);
  await makeExport();
  await says(result, 'Making the file');
  mock.state.awayUntil = Date.now() + 2000;
  await p.evaluate(`new Promise((resolve) => setTimeout(resolve, 10000))`);
  assert.match(await text('export-result'), /Making the file/);
  await ready();
});

test('a failed export says why and what to do, and can be made again', async () => {
  mock.state.exportOutcome = { state: 'failed', size: null, message: 'not enough free disk space: 40 MB needed' };
  await openSettings();
  await makeExport();
  await says(result, 'not enough free disk space: 40 MB needed. Solve this, then make the file again.');
  assert.equal(await p.evaluate(`document.querySelector('#move .row-state').textContent`), '');
  assert.equal(await p.evaluate(`${byId('export-form')}.hidden`), false);
});

test('a host without export shows no section', async () => {
  mock.state.exportServed = false;
  await p.goto(`${base}/settings.html`);
  await p.waitFor(`document.querySelector('#user-list li') !== null`, { what: 'users' });
  await p.evaluate(`new Promise((resolve) => setTimeout(resolve, 500))`);
  assert.equal(await p.evaluate(`${byId('move')}.hidden`), true);
});

const on = (step, options) => p.waitFor(`document.querySelector('[data-step="${step}"]')?.hidden === false`, { what: `step ${step}`, ...options });
const START = '[data-step="start"]';
const startResult = `document.querySelector('${START} [data-result]')`;
const startButton = `document.querySelector('${START} [type="submit"]')`;

/** A clean tab with a setup session on the first step. */
async function openSetup(setup = {}) {
  mock.state.setup = { key: KEY, wrong: 0, unsaved: false, publicCheck: null, password: PASSWORD, ...setup };
  await p.goto(`${base}/__mock/blank`);
  await send('Network.clearBrowserCookies', {});
  await p.evaluate(`sessionStorage.clear()`);
  await send('Page.navigate', { url: `${base}/setup#key=${KEY}` });
  await on('start');
}

const choose = (value) => p.evaluate(`document.querySelector('input[name="start"][value="${value}"]').click()`);

async function pickFile() {
  const { result: input } = await send('Runtime.evaluate', { expression: byId('f-export') });
  await send('DOM.setFileInputFiles', { files: [file], objectId: input.objectId });
}

async function bring(password = PASSWORD) {
  await choose('bring');
  await pickFile();
  await fill('f-export-password', password);
  await clickSubmit(START);
}

const moved = () => on('moved', { timeout: 60000 });
const uploads = () => writes().filter(([method]) => method === 'PUT').length;

test('"Start fresh" is chosen; the file and its password are asked only to bring over a server', async () => {
  await openSetup();
  assert.equal(await p.evaluate(`document.querySelector('input[name="start"]:checked').value`), 'fresh');
  assert.equal(await p.evaluate(`${byId('bring')}.hidden`), true);
  assert.equal(await p.evaluate(`${startButton}.textContent`), 'Next');
  await choose('bring');
  assert.equal(await p.evaluate(`${byId('bring')}.hidden`), false);
  assert.equal(await p.evaluate(`${startButton}.disabled`), true);
  assert.deepEqual(await small(START), []);
  await shots('setup-choice', START);
  await choose('fresh');
  await clickSubmit(START);
  await on('address');
  await p.evaluate(`document.querySelector('[data-step="address"] [data-back]').click()`);
  await on('start');
});

test('a good import shows the upload, goes through the restart and ends at the sign-in', async () => {
  let release;
  await openSetup({ uploadGate: new Promise((resolve) => { release = resolve; }), importMs: 60_000 });
  await bring();
  await says(startResult, 'Sending the file');
  assert.equal(await p.evaluate(`${byId('upload')}.hidden`), false);
  assert.equal(await p.evaluate(`${byId('f-export')}.disabled`), true);
  await shots('setup-upload', START);
  release();
  await on('moving');
  assert.equal(await focused(), 'moving-heading');
  assert.equal(mock.state.setup.file.type, 'application/octet-stream');
  assert.equal(mock.state.setup.file.text, 'the export');
  assert.deepEqual(writes(), [['POST', '/setup/unlock'], ['PUT', '/setup/import/file'], ['POST', '/setup/import']]);

  // A reload while it runs.
  await p.goto(`${base}/setup`);
  await on('moving');
  await p.speedUp(10);
  mock.state.awayUntil = Date.now() + 2000;
  mock.state.setup.imports.endsAt = Date.now() + 500;
  await p.evaluate(`new Promise((resolve) => setTimeout(resolve, 10000))`);
  assert.equal(await p.evaluate(`document.querySelector('[data-step="moving"]').hidden`), false);
  await moved();
  assert.equal(await text('moved-heading'), '10 links and 1 person are here');
  assert.equal(await focused(), 'moved-heading');
  const left = await p.evaluate(`document.querySelector('[data-step="moved"] ol').textContent`);
  for (const part of ['Stop the old server', 'Point nginx here', new URL(base).host, 'Sign in as before']) assert.ok(left.includes(part), part);
  await shots('setup-done', '[data-step="moved"]');

  // The session is gone with the old login keys: a reload still shows the result.
  await p.goto(`${base}/setup`);
  await moved();
});

test('after a wrong password only the password is typed again', async () => {
  await openSetup();
  await bring('not the password');
  await p.waitFor(`${startResult}.textContent.includes('the password is wrong')`, { what: 'refusal', timeout: 20000 });
  assert.match(await p.evaluate(`${startResult}.textContent`), /To try again, type the password\.$/);
  assert.equal(await focused(), 'f-export-password');
  assert.equal(await p.evaluate(`${byId('f-export-password')}.value`), '');
  assert.equal(await p.evaluate(`${byId('f-export')}.files[0].name`), 'squirrel-old.squirrel');
  await shots('setup-failed', START);

  await fill('f-export-password', PASSWORD);
  await p.press('Enter');
  await moved();
  assert.equal(uploads(), 1);
});

test('a reload after a failed import needs no file', async () => {
  await openSetup();
  await bring('not the password');
  await p.waitFor(`${startResult}.textContent.includes('type the password')`, { what: 'refusal', timeout: 20000 });
  await p.goto(`${base}/setup`);
  await p.waitFor(`${startResult}.textContent.includes('you do not have to choose it')`, { what: 'refusal again' });
  await fill('f-export-password', PASSWORD);
  await p.press('Enter');
  await moved();
  assert.equal(uploads(), 1);
});

for (const [name, message] of [
  ['of a newer Squirrel', 'the export is from a newer Squirrel (9.0.0, this server has 1.0.0): update this server first. Run: update. Nothing was changed'],
  ['that goes back', 'Squirrel is not healthy with the data of the export'],
]) {
  test(`an import ${name} says why`, async () => {
    await openSetup({ importFailure: message });
    await bring();
    await p.waitFor(`${startResult}.textContent.includes(${JSON.stringify(message)})`, { what: message, timeout: 20000 });
    assert.equal(await p.evaluate(`document.querySelector('input[name="start"]:checked').value`), 'bring');
    assert.equal(await focused(), 'f-export-password');
  });
}

test('a stopped upload says what to do and keeps the file and the password', async () => {
  await openSetup({ uploadStops: true });
  await bring();
  await says(startResult, 'The upload stopped', { timeout: 20000 });
  assert.equal(await p.evaluate(`${byId('f-export')}.files.length`), 1);
  assert.equal(await p.evaluate(`${byId('f-export-password')}.value`), PASSWORD);
  mock.state.setup.uploadStops = false;
  await clickSubmit(START);
  await moved();
});

test('a file that the server lost is sent again', async () => {
  await openSetup();
  await bring('not the password');
  await p.waitFor(`${startResult}.textContent.includes('type the password')`, { what: 'refusal', timeout: 20000 });
  mock.state.setup.file = null;
  await fill('f-export-password', PASSWORD);
  await p.press('Enter');
  await says(startResult, 'no longer has the file');
  await clickSubmit(START);
  await moved();
  assert.equal(uploads(), 2);
});

test('the choice and the sending work with the keyboard only', async () => {
  await openSetup();
  await p.evaluate(`document.querySelector('input[name="start"]:checked').focus()`);
  for (const type of ['keyDown', 'keyUp']) await send('Input.dispatchKeyEvent', { type, key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40 });
  assert.equal(await p.evaluate(`${byId('bring')}.hidden`), false);
  const tab = async () => {
    for (const type of ['keyDown', 'keyUp']) await send('Input.dispatchKeyEvent', { type, key: 'Tab', code: 'Tab', windowsVirtualKeyCode: 9 });
  };
  await tab();
  assert.equal(await focused(), 'f-export');
  await pickFile();
  for (let i = 0; i < 5 && await focused() !== 'f-export-password'; i++) await tab();
  await p.type('#f-export-password', PASSWORD);
  await p.press('Enter');
  await moved();
});
