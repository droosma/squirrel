// The forest scene above the list (#700) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the screenshots at 390, 720 and 1280 px, light and dark.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const STATUSES = ['captured', 'processing', 'summarised', 'processed', 'needs-extractor', 'blocked-quota', 'failed', 'blocked-auth'];
const item = (status, id = status) => ({
  id, url: `https://example.com/${id}`, title: `A link that is ${status}`, status,
  summary: status === 'summarised' ? 'Keep events small and versioned.' : null, capturedAt: '2026-12-01T10:00:00.000Z',
});

const MATE = `document.querySelector('.scene .mate picture')?.className`;
const DIGGING = `${MATE} === 'squirrel squirrel-burying'`;
const HOLDING = `${MATE} === 'squirrel squirrel-holding'`;
const box = (selector) => p.evaluate(`(() => { const r = document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, width: r.width, height: r.height }; })()`);
const view = (width) => browser.send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const emulate = (scheme, motion = 'no-preference') => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: motion }] }, p.sessionId);
// The pictures of the scene that this page asked for.
const scenes = () => p.evaluate(`performance.getEntriesByType('resource').map((e) => new URL(e.name).pathname).filter((path) => path.includes('/pan-')).sort()`);

async function open(count) {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.querySelectorAll('#server-list li.item').length === ${count}`, { what: 'the rows' });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  mock.state.items.clear();
  mock.state.queue.clear();
  mock.state.admin = false;
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the squirrel digs while an item is processing and holds its acorn after that', async () => {
  mock.seed([item('processing'), item('summarised')]);
  await open(2);
  await p.waitFor(DIGGING, { what: 'digging' });
  Object.assign(mock.state.items.get('processing'), { status: 'summarised', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }] });
  await p.waitFor(HOLDING, { what: 'holding', timeout: 20000 });
});

test('the squirrel holds its acorn when no item is processing', async () => {
  mock.seed(STATUSES.filter((s) => s !== 'processing').map((s) => item(s)));
  await open(STATUSES.length - 1);
  assert.equal(await p.evaluate(HOLDING), true);
  assert.equal(await p.evaluate(`document.querySelectorAll('.air > i').length`), 9);
});

test('390 px: the scene is 222 px high; the tabs, with an admin link and a count of 99, do not overlap the squirrel', async () => {
  mock.state.admin = true;
  const ids = Array.from({ length: 99 }, (_, i) => `q${i}`);
  mock.seed(ids.map((id) => item('summarised', id)));
  for (const id of ids) mock.state.queue.set(id, { queuedAt: '2026-12-01T10:00:00.000Z', done: false });
  await open(50);
  await p.waitFor(`document.getElementById('queue-count').textContent === '99' && document.getElementById('settings-link') !== null`, { what: 'the count and the admin link' });
  assert.equal(await p.evaluate(`document.getElementById('settings-link').closest('.tabs') !== null`), true);
  assert.equal((await box('.scene')).height, 222);
  assert.ok((await box('.scene .tabs')).bottom <= (await box('.scene .mate picture')).top);
  assert.ok((await box('.scene .mate picture')).bottom <= (await box('.scene')).bottom);
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true);
  // More entries than fit: the row wraps and stays above the squirrel.
  await p.evaluate(`document.querySelector('.scene .tabs').append(...[1, 2, 3].map(() => Object.assign(document.createElement('a'), { href: '#', textContent: 'Another page' })))`);
  const tabs = await box('.scene .tabs');
  assert.ok(tabs.height > 80, `two rows: ${tabs.height}`);
  assert.ok(tabs.bottom <= (await box('.scene .mate picture')).top);
});

test('the page loads the scene of one theme only', async () => {
  for (const [scheme, picture] of [['light', '/art/1/pan-day.webp'], ['dark', '/art/1/pan-night.webp']]) {
    await emulate(scheme);
    await open(0);
    await p.waitFor(`performance.getEntriesByType('resource').some((e) => e.name.includes('/pan-'))`, { what: 'the scene' });
    assert.deepEqual(await scenes(), [picture], scheme);
  }
});

test('reduced motion: no light moves and the squirrel is a still picture', async () => {
  for (const scheme of ['light', 'dark']) {
    await emulate(scheme, 'reduce');
    await open(0);
    assert.equal(await p.evaluate(`[...document.querySelectorAll('.air > i')].every((i) => getComputedStyle(i).animationName === 'none')`), true, scheme);
    await p.waitFor(`document.querySelector('.scene .mate img').currentSrc.endsWith('-still.webp')`, { what: 'the still' });
  }
});

test('1280 px: a band of 180 px with the search field in it and the filter pane below it', async () => {
  await view(1280);
  mock.seed(Array.from({ length: 30 }, (_, i) => item('summarised', `d${i}`)));
  await open(30);
  const scene = await box('.scene');
  assert.deepEqual([scene.left, scene.height, scene.width], [0, 180, await p.evaluate(`document.documentElement.clientWidth`)]);
  const search = await box('.search-box');
  assert.ok(search.top >= scene.top && search.bottom <= scene.bottom, `search ${search.top}-${search.bottom}`);
  assert.equal((await box('#filter-panel')).top, 180);
  const mate = await box('.scene .mate picture');
  for (const selector of ['.search-box', '.scene .tabs a:last-child', '#auth-link']) assert.ok((await box(selector)).right <= mate.left || (await box(selector)).bottom <= mate.top, selector);
  // Scrolled past the band, the search field and the pane stay at hand.
  await p.evaluate(`window.scrollTo(0, 600)`);
  await p.waitFor(`document.getElementById('filter-panel').getBoundingClientRect().top === 0`, { what: 'the pane at the top' });
  assert.equal((await box('.search-box')).top, 12);
});

test('proof shots at 390, 720 and 1280 px, light and dark (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT is not set');
  mock.seed(STATUSES.map((s) => item(s)));
  for (const width of [390, 720, 1280]) {
    for (const scheme of ['light', 'dark']) {
      await view(width);
      await emulate(scheme, 'reduce');
      await open(STATUSES.length);
      await p.waitFor(`document.querySelector('.account-menu') && [...document.images].every((i) => i.complete)`, { what: 'images' });
      await new Promise((r) => setTimeout(r, 500)); // the background pictures
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png' }, p.sessionId);
      await writeFile(`${process.env.SHOT}-top-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
    }
  }
});

const picture = (selector, pseudo) => p.evaluate(`getComputedStyle(document.querySelector('${selector}'), ${JSON.stringify(pseudo)}).backgroundImage`);

test('signed out: the welcome view has a button per provider, visible at 390 x 660 px without scrolling (#701)', async () => {
  Object.assign(mock.state, { auth: false, providers: ['github', 'aad'] });
  try {
    await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 660, deviceScaleFactor: 1, mobile: false }, p.sessionId);
    for (const [scheme, art] of [['light', 'hero-day'], ['dark', 'hero-night']]) {
      await emulate(scheme);
      await p.goto(`${base}/index.html`);
      await p.waitFor(`!document.getElementById('welcome').hidden`, { what: 'welcome' });
      assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#welcome a.oauth')].map((a) => a.textContent)`), ['Sign in with GitHub', 'Sign in with Microsoft']);
      assert.ok((await box('#welcome a.oauth:last-child')).bottom <= 660, scheme);
      assert.equal(await p.evaluate(`window.scrollY`), 0);
      assert.match(await picture('#welcome', '::before'), new RegExp(art));
      assert.equal((await box('.scene .tabs')).height, 0);
      assert.ok((await box('#add-link')).height >= 44);
      assert.ok((await box('#add-link')).left > 280, 'Add sits in the corner, not over the squirrel');
    }
  } finally {
    Object.assign(mock.state, { auth: true, providers: ['github'] });
  }
});

test('signed out from 700 px: the wide picture with the text on the right side (#701)', async () => {
  mock.state.auth = false;
  try {
    for (const [scheme, art] of [['light', 'wide-day'], ['dark', 'wide-night']]) {
      await view(1280);
      await emulate(scheme);
      await p.goto(`${base}/index.html`);
      await p.waitFor(`!document.getElementById('welcome').hidden`, { what: 'welcome' });
      assert.match(await picture('#welcome', null), new RegExp(art));
      assert.ok((await box('#welcome .hello-card')).left > 640, scheme);
      assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 1280`), true);
    }
  } finally {
    mock.state.auth = true;
  }
});

test('390 px: Add sits next to the account menu, and large text does not scroll sideways', async () => {
  mock.state.admin = true;
  mock.seed(STATUSES.map((s) => item(s)));
  await open(STATUSES.length);
  await p.waitFor(`document.querySelector('.account-menu') && document.getElementById('settings-link')`, { what: 'the account menu' });
  assert.ok((await box('#auth-link')).left - (await box('#add-link')).right <= 16);
  await p.evaluate(`document.documentElement.style.fontSize = '200%'`);
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true);
});
