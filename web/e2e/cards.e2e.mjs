// The paper card of one item and its status gem (#699), and the rows of the overview in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the 390 px and 1280 px screenshots, light and dark.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

// Each status, its word on the row and its tone. The last one is a status this client does not know.
const STATUSES = [
  ['captured', 'info'], ['processing', 'info'], ['summarised', 'ok'], ['processed', 'ok'],
  ['needs-extractor', 'attn'], ['blocked-quota', 'attn'], ['failed', 'danger'], ['blocked-auth', 'danger'], ['mystery', null],
];
const items = (statuses) => statuses.map(([status], i) => ({
  id: status, url: `https://example.com/${status}`, title: `A link that is ${status}`, status,
  summary: status === 'summarised' ? 'Keep events small and versioned.' : null, tags: status === 'summarised' ? ['rust'] : [],
  progress: status === 'processing' ? { step: 'summarise', index: 3, total: 4 } : null,
  capturedAt: `2026-12-01T${String(20 - i).padStart(2, '0')}:00:00.000Z`,
}));

const row = (id) => `document.querySelector('#server-list li.item[data-id="${id}"]')`;
const gem = (id) => `${row(id)}.querySelector('.meta > .gem')`;
const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const media = (name, value) => browser.send('Emulation.setEmulatedMedia', { features: [{ name, value }] }, p.sessionId);

async function openItem(id) {
  await p.goto(`${base}/index.html?item=${id}`);
  await p.waitFor(`${row(id)} !== null`, { what: id });
}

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
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the card of an item shows a gem with its status word and tone, first on the card; no gem turns on load', async () => {
  mock.seed(items(STATUSES));
  for (const [status, tone] of STATUSES) {
    await openItem(status);
    assert.deepEqual(await p.evaluate(`[${gem(status)}.textContent, ${gem(status)}.className, ${row(status)}.querySelector('.meta').firstElementChild === ${gem(status)}]`),
      [status, tone ? `gem tone-${tone}` : 'gem', true], status);
    assert.equal(await p.evaluate(`document.querySelectorAll('.gem.turn').length`), 0);
  }
  await openItem('summarised');
  // The source type and the date are plain words, not badges.
  assert.deepEqual(await p.evaluate(`[...${row('summarised')}.querySelectorAll('.meta > .source, .meta > time')].map((e) => [e.localName, e.className])`), [['span', 'source'], ['time', '']]);
  assert.equal(await p.evaluate(`getComputedStyle(${row('summarised')}.querySelector('h3')).fontFamily.startsWith('Fraunces')`), true);
});

test('a live update with a new status turns the gem once; the same status does not', async () => {
  mock.seed(items([['processing']]));
  await openItem('processing');
  // Count each gem that arrives with the turn class.
  await p.evaluate(`(() => { window.turns = 0; new MutationObserver((list) => {
    for (const m of list) for (const n of m.addedNodes) if (n.matches?.('.gem.turn')) window.turns++;
  }).observe(document.getElementById('server-list'), { childList: true, subtree: true }); })()`);
  const item = mock.state.items.get('processing');
  item.summary = 'A first part.';
  await p.waitFor(`${row('processing')}.querySelector('p.summary') !== null`, { what: 'the same status', timeout: 10000 });
  assert.equal(await p.evaluate(`window.turns + document.querySelectorAll('.gem.turn').length`), 0);
  Object.assign(item, { status: 'summarised', steps: [{ step: 'fetch', status: 'done', runId: 'r1' }] });
  await p.waitFor(`${gem('processing')}.textContent === 'summarised'`, { what: 'the new status', timeout: 20000 });
  assert.equal(await p.evaluate(`window.turns`), 1);
  assert.equal(await p.evaluate(`${gem('processing')}.classList.contains('tone-ok')`), true);
  await p.waitFor(`!${gem('processing')}.classList.contains('turn')`, { what: 'the turn ends' });
});

test('a title of 300 characters and a long URL stay inside the card', async () => {
  const long = 'x'.repeat(300);
  mock.seed([
    { id: 'title', url: `https://example.com/${long}`, title: long, status: 'summarised', capturedAt: '2026-12-01T10:00:00.000Z' },
    { id: 'url', url: `https://example.com/${long}`, title: null, status: 'summarised', capturedAt: '2026-12-01T09:00:00.000Z' },
  ]);
  for (const w of [390, 1280]) {
    await width(w);
    await open(2);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= window.innerWidth`), true, `no side scroll at ${w}`);
    assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('#server-list li.item')].flatMap((li) => {
      const card = li.getBoundingClientRect();
      return [...li.querySelectorAll('h3, .url')].filter((e) => e.getBoundingClientRect().right > card.right || e.scrollWidth > e.clientWidth && !e.matches('.url')).map((e) => li.dataset.id + ' ' + e.localName);
    })`), [], `inside the card at ${w}`);
  }
});

test('proof shots at 390 px and 1280 px, light and dark (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT is not set');
  mock.seed(items(STATUSES.slice(0, -1)));
  await media('prefers-reduced-motion', 'reduce');
  for (const w of [390, 1280]) {
    for (const scheme of ['light', 'dark']) {
      await width(w);
      await browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: 'reduce' }] }, p.sessionId);
      await open(STATUSES.length - 1);
      await p.waitFor(`[...document.images].every((i) => i.complete)`, { what: 'images' });
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
      await writeFile(`${process.env.SHOT}-list-${w}-${scheme}.png`, Buffer.from(data, 'base64'));
    }
  }
  await media('prefers-reduced-motion', 'no-preference');
});

test('an item that loads with a problem shows a still picture; one that fails on screen moves', async () => {
  const src = (id) => p.evaluate(`${row(id)}.querySelector('picture.squirrel-stuck img').getAttribute('src')`);
  mock.seed(items([['failed'], ['processing']]));
  await openItem('failed');
  assert.equal(await src('failed'), '/art/1/stuck-still.webp');
  await openItem('processing');
  Object.assign(mock.state.items.get('processing'), { status: 'failed', steps: [{ step: 'fetch', status: 'failed', runId: 'r1' }] });
  await p.waitFor(`${row('processing')}.querySelector('picture.squirrel-stuck') !== null`, { what: 'the failure', timeout: 20000 });
  assert.equal(await src('processing'), '/art/1/stuck.webp');
});
