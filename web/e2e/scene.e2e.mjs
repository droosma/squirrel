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

const overlap = (a, b) => a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom;
const boxes = (selector) => p.evaluate(`[...document.querySelectorAll(${JSON.stringify(selector)})].map((e) => { const r = e.getBoundingClientRect(); return { left: r.left, right: r.right, top: r.top, bottom: r.bottom, height: r.height }; })`);
const style = (selector, property) => p.evaluate(`getComputedStyle(document.querySelector(${JSON.stringify(selector)}))[${JSON.stringify(property)}]`);

// A queue count of 99 makes the row of signs as wide as it gets.
async function openFull() {
  mock.state.admin = true;
  const ids = Array.from({ length: 99 }, (_, i) => `q${i}`);
  mock.seed(ids.map((id) => item('summarised', id)));
  for (const id of ids) mock.state.queue.set(id, { queuedAt: '2026-12-01T10:00:00.000Z', done: false });
  await open(50);
  await p.waitFor(`document.getElementById('queue-count').textContent === '99' && document.getElementById('settings-link') !== null`, { what: 'the count and the admin link' });
}

for (const [width, height] of [[390, 222], [720, 222], [1024, 180], [1280, 180]]) {
  test(`${width} px: wooden signs at the bottom left, the squirrel at the right edge over the lower edge`, async () => {
    await view(width);
    await openFull();
    assert.equal(await p.evaluate(`document.getElementById('settings-link').closest('.account-panel') !== null`), true);
    const scene = await box('.scene');
    assert.equal(scene.height, height);
    const mate = await box('.scene .mate picture');
    assert.equal(mate.right, await p.evaluate(`document.documentElement.clientWidth`));
    assert.ok(mate.bottom > scene.bottom, `the squirrel ${mate.bottom} stands over ${scene.bottom}`);
    const signs = await boxes('.scene .tabs a');
    assert.equal(signs[0].left, width < 1024 ? 14 : 24);
    assert.equal(scene.bottom - signs.at(-1).bottom <= 17, true, 'at the bottom');
    for (const sign of signs) {
      assert.ok(sign.height >= 44);
      assert.equal(overlap(sign, mate), false);
      if (width >= 1024) assert.equal(overlap(sign, await box('.search-box')), false, 'the search field');
    }
    assert.match(await style('.scene .tabs a', 'backgroundImage'), /wood\.webp/);
    // Light brand text over a dark shade, not on a pill.
    assert.equal(await style('.scene .brand', 'color'), 'rgb(255, 251, 233)');
    assert.equal(await style('.scene .brand', 'backgroundColor'), 'rgba(0, 0, 0, 0)');
    assert.match(await style('.scene .bar', 'backgroundImage'), /rgba\(16, 26, 8, 0\.74\)/);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= ${width}`), true);
  });
}

test('390 px: more signs than fit wrap beside the squirrel and make the scene higher', async () => {
  await openFull();
  await p.evaluate(`document.querySelector('.scene .tabs').append(...[1, 2, 3].map(() => Object.assign(document.createElement('a'), { href: '#', textContent: 'Another page' })))`);
  assert.ok((await box('.scene')).height > 222);
  const mate = await box('.scene .mate picture');
  const brand = await box('.scene .brand');
  for (const sign of await boxes('.scene .tabs a')) assert.ok(!overlap(sign, mate) && sign.top >= brand.bottom);
});

test('320 px and 390 px: the signs of the three pages stand on one row beside the squirrel, also for an admin', async () => {
  for (const width of [320, 390]) {
    // A phone has overlay scrollbars, so its page is the full width.
    await browser.send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: true }, p.sessionId);
    await openFull();
    const signs = await boxes('.scene .tabs a');
    assert.equal(signs.length, 3, `${width}`);
    assert.equal(new Set(signs.map((a) => Math.round(a.top))).size, 1, `${width}`);
    const mate = await box('.scene .mate picture');
    for (const sign of signs) assert.equal(overlap(sign, mate), false, `${width}`);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= ${width}`), true, `${width}`);
  }
});

test('the lights rise and fade', async () => {
  await open(0);
  assert.equal(await style('.air > i', 'animationName'), 'drift');
  assert.equal(await style('.air > i', 'animationDirection'), 'normal');
});

test('the page loads the scene of one theme only', async () => {
  for (const [scheme, picture] of [['light', '/art/1/pan-day.webp'], ['dark', '/art/1/pan-night.webp']]) {
    await emulate(scheme);
    await open(0);
    await p.waitFor(`performance.getEntriesByType('resource').some((e) => e.name.includes('/pan-'))`, { what: 'the scene' });
    assert.deepEqual([...new Set(await scenes())], [picture], scheme);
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

// A write on <html> restyles every card, which stalls the scroll of a long list on a slow phone (#780).
test('390 px: a scroll writes no style on the page; a window that grows wide gets the lower edge of the scene', async () => {
  mock.seed(Array.from({ length: 30 }, (_, i) => item('summarised', `s${i}`)));
  await open(30);
  const written = () => p.evaluate(`document.documentElement.style.getPropertyValue('--scene-shown')`);
  await p.evaluate(`new Promise((done) => { addEventListener('scroll', () => requestAnimationFrame(done), { once: true }); window.scrollTo(0, 100); })`);
  assert.equal(await written(), '');
  await view(1280);
  await p.waitFor(`document.documentElement.style.getPropertyValue('--scene-shown') !== ''`, { what: 'the lower edge' });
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
      assert.match(await picture('#welcome .pic', '::before'), new RegExp(art));
      // As the prototype: a wooden button, text on the page colour, lights in the air, three rays by day only (#776).
      assert.match(await picture('#welcome a.oauth', null), /wood\.webp/);
      assert.equal(await picture('#welcome .hello-card', null), 'none');
      assert.equal(await p.evaluate(`document.querySelectorAll('#welcome .air > i').length`), 14);
      assert.equal(await p.evaluate(`getComputedStyle(document.querySelector('#welcome .air > i')).animationName`), 'rise');
      assert.equal(await p.evaluate(`document.querySelectorAll('#welcome .rays > i').length`), 3);
      assert.equal(await p.evaluate(`getComputedStyle(document.querySelector('#welcome .rays')).display`), scheme === 'light' ? 'block' : 'none');
      assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true);
      assert.equal((await box('.scene .tabs')).height, 0);
      assert.ok((await box('#add-link')).height >= 44);
      assert.ok((await box('#add-link')).left > 280, 'Add sits in the corner, not over the squirrel');
      assert.equal(await p.evaluate(`getComputedStyle(document.querySelector('.scene .bar')).backgroundImage`), 'none');
    }
  } finally {
    Object.assign(mock.state, { auth: true, providers: ['github'] });
  }
});

test('signed out with reduced motion: the rays and the lights of the welcome view stand still (#776)', async () => {
  mock.state.auth = false;
  try {
    for (const scheme of ['light', 'dark']) {
      await emulate(scheme, 'reduce');
      await p.goto(`${base}/index.html`);
      await p.waitFor(`!document.getElementById('welcome').hidden`, { what: 'welcome' });
      // 3 rays and 14 lights: every() alone is also true for none.
      const names = await p.evaluate(`[...document.querySelectorAll('#welcome :is(.rays, .air) > i')].map((i) => getComputedStyle(i).animationName)`);
      assert.deepEqual(names, Array(17).fill('none'), scheme);
      assert.equal(await p.evaluate(`getComputedStyle(document.querySelector('#welcome .rays > i')).opacity`), '0.45', scheme);
    }
  } finally {
    mock.state.auth = true;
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
