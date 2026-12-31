// The steps of an update on the Settings page (#1171, capture contract v40) in headless Chromium against the mock API.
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

const ALL = ['download', 'verify', 'quiet', 'backup', 'install', 'database', 'restart', 'check'];
const NOTES = 'https://github.com/droosma/squirrel/releases/tag/v0.29.0';
const NEWS = ['Squirrel now shows each step of an update.', 'The download shows how far it is.', 'A failed update says at which step.'];
const SECONDS = [21, 4, 2, 9, 34, 3, 6, 5];
const stamp = (i) => new Date(Date.UTC(2026, 11, 30, 10, 0, SECONDS.slice(0, i).reduce((a, b) => a + b, 0))).toISOString().replace('.000', '');
const at = (step, extra = {}, names = [...ALL.slice(0, ALL.indexOf(step)), step]) => ({
  current: '0.28.0', latest: '0.29.0', available: true, notesUrl: NOTES, state: 'running', from: '0.28.0', to: '0.29.0', message: null,
  step, stepAt: stamp(names.length - 1), startedAt: stamp(0), progress: null, size: null,
  steps: names.map((name, i) => ({ step: name, at: stamp(i) })), news: NEWS, ...extra,
});
const DOWNLOAD = () => at('download', { progress: 0.4375, size: 96_000_000 });
const DONE = () => at('check', { state: 'done', current: '0.29.0', available: false });

const set = (update) => { mock.state.update = update; };
const open = async (page = p) => {
  await page.goto(`${base}/__mock/blank`);
  await page.goto(`${base}/settings.html#version`);
};
const rows = (page = p) => page.evaluate(`[...document.querySelectorAll('.update-steps li')].map((li) => li.dataset.step + ':' + li.dataset.status)`);
const buttons = () => p.evaluate(`[...document.querySelectorAll('dialog.restart-dialog button')].filter((b) => b.checkVisibility()).map((b) => b.textContent)`);
const runs = (step, page = p, status = 'now') => page.waitFor(`document.querySelector('.update-steps li[data-status="${status}"]')?.dataset.step === '${step}'`, { what: `${status} ${step}`, timeout: 15000 });
const name = (step) => p.evaluate(`document.querySelector('.update-steps li[data-step="${step}"] .update-name').textContent`);
const heard = () => p.evaluate(`document.getElementById('restart-text').textContent`);
const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 800, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const media = (features) => browser.send('Emulation.setEmulatedMedia', { features }, p.sessionId);

/** The pop-up by day and by night at 390 and 1280 px, and 320 px wide: nothing scrolls sideways. */
async function look(shot) {
  for (const colour of ['light', 'dark']) {
    await media([{ name: 'prefers-color-scheme', value: colour }]);
    for (const w of [1280, 320, 390]) {
      await width(w);
      assert.equal(await p.evaluate(`(() => { const d = document.querySelector('dialog.restart-dialog'); return d.scrollWidth <= d.clientWidth && document.documentElement.scrollWidth <= ${w}; })()`), true, `${shot} ${w}`);
      if (!process.env.SHOT || w === 320) continue;
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
      await writeFile(`${process.env.SHOT}-${shot}-${w}-${colour}.png`, Buffer.from(data, 'base64'));
    }
  }
  await media([{ name: 'prefers-color-scheme', value: 'light' }]);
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
  await media([]);
  Object.assign(mock.state, {
    loginsServed: true,
    admin: true, auth: true, requests: [], update: DOWNLOAD(), updateEndsAt: 0, updateAwayFrom: 0, updateAwayUntil: 0, updateFailure: null,
    users: [{ provider: 'github', userId: '1', login: 'tester', name: null, role: 'admin', status: 'active', createdAt: '2026-12-01T10:00:00.000Z', isMe: true }],
  });
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('each step shows in turn; done steps have seconds; done says what is new and loads the new page', async () => {
  await open();
  await popup(p).says('Updating Squirrel to 0.29.0');
  await runs('download');
  assert.equal(await name('download'), 'Downloading, 42 of 96 MB');
  assert.equal(await p.evaluate(`document.querySelector('.update-steps progress').value`), 0.4375);
  assert.deepEqual(await rows(), ALL.map((step, i) => `${step}:${i ? 'todo' : 'now'}`));
  assert.equal(await heard(), 'Downloading');
  assert.deepEqual(await buttons(), ['Hide']);
  await look('download');

  await p.evaluate(`(() => { window.said = []; new MutationObserver(() => window.said.push(document.getElementById('restart-text').textContent)).observe(document.getElementById('restart-text'), { childList: true, characterData: true, subtree: true }); })()`);
  set({ ...DOWNLOAD(), progress: 0.9 });
  await p.waitFor(`document.querySelector('.update-steps progress').value === 0.9`);
  assert.deepEqual(await p.evaluate(`window.said`), [], 'the bytes are not read aloud');

  for (const step of ALL.slice(1)) {
    set(at(step));
    await runs(step);
    assert.equal(await heard(), await name(step).then((text) => text.split(',')[0]));
    assert.deepEqual(await rows(), ALL.map((other, i) => `${other}:${i < ALL.indexOf(step) ? 'done' : other === step ? 'now' : 'todo'}`));
    if (step === 'quiet') assert.equal(await name(step), 'Waiting for running work to finish, at most 9 minutes');
    if (step === 'backup') await look('backup');
    if (step === 'restart') await look('restart');
  }
  assert.equal(await p.evaluate(`window.said.length`), ALL.length - 1, 'each new step once');
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.update-time')].map((e) => e.textContent)`),
    [...SECONDS.slice(0, -1).map((s) => `${s} s`), '']);

  set(DONE());
  await popup(p).says('Squirrel 0.29.0 is here');
  assert.deepEqual(await buttons(), ['Go on']);
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.restart-end li')].map((e) => e.textContent)`), NEWS);
  assert.deepEqual(await p.evaluate(`[document.querySelector('.restart-end a').textContent, document.querySelector('.restart-end a').href, document.activeElement.textContent]`), ['All news', NOTES, 'Go on']);
  await look('done');
  await p.evaluate(`window.old = true`);
  await popup(p).press('Go on');
  await p.waitFor(`window.old === undefined && document.getElementById('version-state')?.textContent === 'Squirrel 0.29.0 is up to date'`, { what: 'the new page', timeout: 15000 });
  await popup(p).gone();
});

test('a reload in the middle, and a second browser, show the pop-up with the steps at once', async () => {
  set(at('backup'));
  await open();
  await runs('backup');
  await open();
  await runs('backup');
  const other = await browser.newPage();
  await open(other);
  await runs('backup', other);
  assert.equal(mock.state.requests.filter((r) => r.method === 'POST' && r.path === '/api/update').length, 0);
});

test('a server that is away for 20 seconds: the list stays and "Restarting" runs', async () => {
  set(at('database'));
  await open();
  await runs('database');
  await p.speedUp(5);
  Object.assign(mock.state, { updateAwayFrom: Date.now(), updateAwayUntil: Date.now() + 4000 });
  await runs('restart');
  assert.equal((await rows()).length, ALL.length);
  set(DONE());
  await popup(p).says('Squirrel 0.29.0 is here', '', { timeout: 30000 });
});

test('a reload while the web host restarts keeps the steps while the server is away', async () => {
  set(at('database'));
  await open();
  await runs('database');
  Object.assign(mock.state, { updateAwayFrom: Date.now(), updateAwayUntil: Infinity });
  await open();
  await popup(p).says('Updating Squirrel to 0.29.0');
  await runs('restart');
  assert.deepEqual(await rows(), ALL.map((step, i) => `${step}:${i < ALL.indexOf('restart') ? 'done' : step === 'restart' ? 'now' : 'todo'}`));
  assert.equal(await p.evaluate(`document.getElementById('version-state').textContent`), 'Could not check for a new version');
  assert.equal(await p.evaluate(`document.querySelector('.update-still').checkVisibility()`), false);
  mock.state.updateAwayUntil = Date.now();
  set(DONE());
  await popup(p).says('Squirrel 0.29.0 is here', '', { timeout: 15000 });
});

test('a done update to a release that is not the latest has the news of its own release and no link', async () => {
  set(at('check'));
  await open();
  await runs('check');
  set({ ...DONE(), latest: '0.30.0', available: true });
  await popup(p).says('Squirrel 0.29.0 is here', '', { timeout: 15000 });
  assert.deepEqual(await p.evaluate(`[document.querySelectorAll('.restart-end li').length, document.querySelectorAll('.restart-end a').length]`), [NEWS.length, 0]);
});

test('the news of v0.30.0 is its opening text', async () => {
  const opening = 'Books and tools stand in the order of the reel, summaries know what is on the screen, and Squirrel keeps a clean version of each article, the base of the speed reader that comes next.';
  set(at('check'));
  await open();
  await runs('check');
  set({ ...DONE(), current: '0.30.0', latest: '0.30.0', to: '0.30.0', news: [opening] });
  await popup(p).says('Squirrel 0.30.0 is here', '', { timeout: 15000 });
  assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('.restart-end li')].map((e) => e.textContent)`), [opening]);
  await look('news');
});

/** The names of "All news" and "Go on" that are not fully on the screen or are covered; empty when both are in view. */
const outOfView = () => p.evaluate(`(() => [...document.querySelectorAll('.restart-end a, .restart-dialog button')].filter((e) => e.checkVisibility()).filter((e) => {
  const r = e.getBoundingClientRect();
  return r.top < 0 || r.left < 0 || r.bottom > innerHeight || r.right > innerWidth || !e.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2));
}).map((e) => e.textContent))()`);

test('with long news "All news" and "Go on" stay in view, also on a small screen with large text', async (t) => {
  const fontSize = (standard) => browser.send('Page.setFontSizes', { fontSizes: { standard } }, p.sessionId);
  t.after(() => fontSize(16));
  set(at('check'));
  await open();
  await runs('check');
  set({ ...DONE(), news: [1, 2, 3].map((n) => `${n} ${'Squirrel says in a long sentence what is new for you. '.repeat(3).trim()}`) });
  await popup(p).says('Squirrel 0.29.0 is here', '', { timeout: 15000 });
  for (const [w, height, font] of [[390, 800, 16], [320, 568, 16], [390, 800, 32], [320, 568, 24], [320, 568, 32]]) {
    await fontSize(font);
    await browser.send('Emulation.setDeviceMetricsOverride', { width: w, height, deviceScaleFactor: 1, mobile: false }, p.sessionId);
    const size = `${w}x${height} at ${font}px`;
    if (process.env.SHOT && font === 32 && w === 320) await writeFile(`${process.env.SHOT}-large-text.png`, Buffer.from((await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId)).data, 'base64'));
    assert.deepEqual(await outOfView(), [], size);
    assert.equal(await p.evaluate(`(() => { const d = document.querySelector('dialog.restart-dialog'); return d.getBoundingClientRect().height <= innerHeight && d.scrollHeight <= d.clientHeight && d.scrollWidth <= d.clientWidth; })()`), true, size);
  }
  assert.equal(await p.evaluate(`(() => { const list = document.querySelector('.restart-news'); return list.scrollHeight > list.clientHeight; })()`), true, 'the news scrolls inside the window');
});

test('Try again keeps the title of the steps, not that of the failure', async () => {
  set(at('backup'));
  await open();
  await runs('backup');
  await p.speedUp(200);
  Object.assign(mock.state, { updateAwayFrom: Date.now(), updateAwayUntil: Infinity });
  await popup(p).says('Squirrel is not back', '', { timeout: 30000 });
  await popup(p).press('Try again');
  assert.equal(await p.evaluate(`document.getElementById('restart-title').textContent`), 'Updating Squirrel to 0.29.0');
});

test('Hide leaves one line in the row Version, which opens the pop-up again', async () => {
  set(at('backup'));
  await open();
  await runs('backup');
  await popup(p).press('Hide');
  await p.waitFor(`!document.querySelector('dialog.restart-dialog').open`);
  const line = () => p.evaluate(`(() => { const b = document.getElementById('version-progress'); return b.checkVisibility() ? b.textContent : null; })()`);
  assert.equal(await line(), 'Updating: making a backup');
  assert.equal(await p.evaluate(`document.activeElement.id`), 'version-progress');
  set(at('install'));
  await p.waitFor(`document.getElementById('version-progress').textContent === 'Updating: installing'`, { timeout: 15000 });
  assert.equal(await p.evaluate(`document.querySelector('dialog.restart-dialog').open`), false);
  await p.evaluate(`document.getElementById('version-progress').click()`);
  await p.waitFor(`document.querySelector('dialog.restart-dialog').open`);
  assert.equal(await line(), null);
  await popup(p).press('Hide');
  set(DONE());
  await popup(p).says('Squirrel 0.29.0 is here', '', { timeout: 15000 });
});

test('a failed update says at which step, why and which release runs', async () => {
  for (const step of [...ALL, 'back']) {
    set(at(ALL.includes(step) ? step : 'restart'));
    await open();
    await p.waitFor(`document.querySelector('.update-steps li') !== null`);
    const names = step === 'back' ? [...ALL, 'back'] : undefined;
    set(at(step, { state: 'failed', message: 'the disk is full' }, names));
    const stopped = step === 'back' ? 'check' : step;
    await popup(p).says('Squirrel was not updated',
      step === 'back' ? 'the disk is full. Squirrel is back on 0.28.0. Nothing is lost.' : 'the disk is full. Squirrel still runs 0.28.0.', { timeout: 15000 });
    await runs(stopped, p, 'failed');
    assert.deepEqual(await buttons(), ['Close']);
    if (step === 'back') await look('failed');
    await popup(p).press('Close');
    await popup(p).gone();
    assert.match(await p.evaluate(`document.getElementById('version-reason').textContent`), /^It stopped at “.+”\. the disk is full$/);
  }
});

test('an unknown step shows as "Working on it"', async () => {
  set(at('polish', {}, ['download', 'polish']));
  await open();
  await runs('polish');
  assert.equal(await name('polish'), 'Working on it');
});

test('a state that does not change for 10 minutes says so, with the command for the server', async () => {
  set(at('install'));
  await open();
  await runs('install');
  assert.equal(await p.evaluate(`document.querySelector('.update-still').checkVisibility()`), false);
  await p.speedUp(200);
  await p.waitFor(`document.querySelector('.update-still').checkVisibility()`, { timeout: 30000 });
  assert.match(await p.evaluate(`document.querySelector('.update-still').textContent`), /tail -n 20 \/var\/log\/squirrel\/update\.log/);
});

test('with reduced motion nothing turns', async () => {
  const animation = () => p.evaluate(`getComputedStyle(document.querySelector('li[data-status="now"] .update-mark')).animationName`);
  await open();
  await runs('download');
  assert.equal(await animation(), 'update-turn');
  await media([{ name: 'prefers-reduced-motion', value: 'reduce' }]);
  assert.equal(await animation(), 'none');
});
