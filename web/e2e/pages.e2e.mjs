// The other pages in the look of the list (#703) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes each page at 390 px, and queue and settings at 1280 px, light and dark.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const PAGES = ['queue', 'topics', 'ask', 'settings', 'note'];
const STATUSES = ['captured', 'processing', 'summarised', 'processed', 'needs-extractor', 'blocked-quota', 'failed', 'blocked-auth'];
const item = (status) => ({
  id: status, url: `https://example.com/${status}`, title: `A link that is ${status}`, status, tags: ['rust'],
  summary: status === 'summarised' ? 'Keep events small and versioned.' : null, capturedAt: '2026-12-01T10:00:00.000Z',
});

// A phone has overlay scrollbars (mobile), so its pages and pictures are the full 390 px wide.
const view = (width) => browser.send('Emulation.setDeviceMetricsOverride', { width, height: 844, deviceScaleFactor: 1, mobile: width < 700 }, p.sessionId);
const emulate = (scheme, motion = 'no-preference') => browser.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: scheme }, { name: 'prefers-reduced-motion', value: motion }] }, p.sessionId);
const height = (selector) => p.evaluate(`document.querySelector('${selector}').getBoundingClientRect().height`);

// Each page with its content on it.
const READY = {
  queue: `document.querySelectorAll('#queue-list li').length > 0`,
  topics: `document.querySelectorAll('#topics li').length > 0`,
  ask: `document.querySelector('#answer-body .squirrel-burying') !== null`,
  settings: `document.querySelectorAll('#user-list li').length > 0 && !document.querySelector('form[data-section="claude"]').hidden`,
  note: `!document.getElementById('share').hidden`,
};

// A share that waits on the device, as the service worker stores it (lib/db.js).
async function share() {
  await p.goto(`${base}/note.html?id=none`);
  await p.waitFor(`document.getElementById('status').textContent !== ''`, { what: 'the empty note page' });
  await p.evaluate(`import('/lib/db.js').then((db) => db.putRecord({ id: 'shared', url: 'https://example.com/shared', title: 'A shared link', state: 'pending-note', schemaVersion: 2, capturedAt: new Date().toISOString(), updatedAt: new Date().toISOString() }))`);
}

async function open(page) {
  if (page === 'note') await share();
  const query = { note: '?id=shared', ask: '?ask=a1' }[page] ?? '';
  await p.goto(`${base}/${page}.html${query}`);
  await p.waitFor(`${READY[page]} && document.getElementById('settings-link') !== null`, { what: page });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  Object.assign(mock.state, { admin: true });
  mock.state.items.clear();
  mock.state.queue.clear();
  mock.seed(STATUSES.map(item));
  mock.seedQueue(['summarised', 'processed', 'failed'].map((id) => ({ id, estimate: { seconds: 360, kind: 'read' } })));
  mock.state.topics = [{ id: 't1', name: 'Distributed systems', kind: 'topic', state: 'active', itemCount: 2, itemIds: ['summarised'], entities: [], digest: null }];
  mock.state.asks = [{ id: 'a1', question: 'What do I know about events?', status: 'answering', answer: null, citations: [], evidence: null, createdAt: '2026-12-01T10:00:00.000Z', answeredAt: null, error: null }];
  mock.state.users = [
    { provider: 'github', userId: '1', login: 'octocat', name: 'Octo Cat', role: 'admin', status: 'active' },
    { provider: 'github', userId: '2', login: 'hubot', name: 'Hubot', role: 'user', status: 'active' },
  ];
  await view(390);
  await emulate('light');
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('every page: the header links in the order of the list, a scene of 120 px without a squirrel, nothing sideways at 390 px', async () => {
  for (const page of PAGES) {
    await open(page);
    assert.deepEqual(await p.evaluate(`[...document.querySelectorAll('header .tabs a')].map((a) => a.getAttribute('href'))`), ['/queue.html', '/topics.html', '/ask.html'], page);
    assert.equal(await p.evaluate(`document.querySelector('header .account-panel #settings-link') !== null`), true, page);
    assert.equal(await height('header.scene'), 120, page);
    assert.match(await p.evaluate(`getComputedStyle(document.querySelector('header')).backgroundImage`), /pan-day/, page);
    assert.equal(await p.evaluate(`document.querySelectorAll('header picture').length`), 0, page);
    assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 390`), true, page);
  }
});

test('a waiting ask shows the digging squirrel next to its words', async () => {
  await open('ask');
  assert.equal(await p.evaluate(`document.querySelector('#answer-body .squirrel-burying + .status').textContent`), 'Writing an answer…');
});

test('the note page holds the share, and after Save leaves at once with the stashed squirrel', async () => {
  await share();
  await p.goto(`${base}/note.html?id=shared&from=share`);
  await p.waitFor(READY.note, { what: 'the note page' });
  assert.equal(await p.evaluate(`document.querySelector('#share-art .squirrel-holding') !== null`), true);
  // The close is the last step of a save. The animation of the squirrel is far longer than this limit.
  await p.evaluate(`window.close = () => { window.__closed = { after: performance.now() - window.__pressed, stashed: document.querySelector('#stashed:not([hidden]) .squirrel-stashed') !== null }; }; window.__pressed = performance.now(); document.getElementById('save').click()`);
  await p.waitFor(`window.__closed !== undefined`, { what: 'the close' });
  const closed = await p.evaluate(`window.__closed`);
  assert.equal(closed.stashed, true);
  assert.ok(closed.after < 1000, `${closed.after} ms`);
});

test('Done in the queue fades the card out, as Archive does on the list', async () => {
  await open('queue');
  await p.evaluate(`new MutationObserver((changes) => { if (changes.some((c) => c.target.classList.contains('removing'))) window.__faded = true; }).observe(document.getElementById('queue-list'), { subtree: true, attributeFilter: ['class'] }); document.querySelector('#queue-list button.primary').click()`);
  await p.waitFor(`document.querySelectorAll('#queue-list li').length === 2`, { what: 'the card is gone' });
  assert.equal(await p.evaluate(`window.__faded`), true);
});

test('proof shots at 390 px, and queue and settings at 1280 px, light and dark (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT is not set');
  for (const scheme of ['light', 'dark']) {
    for (const [width, pages] of [[390, PAGES], [1280, ['queue', 'settings']]]) {
      for (const page of pages) {
        await view(width);
        await emulate(scheme, 'reduce');
        await open(page);
        await p.waitFor(`[...document.images].every((i) => i.complete)`, { what: 'images' });
        await new Promise((r) => setTimeout(r, 500)); // the background pictures
        const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
        await writeFile(`${process.env.SHOT}-${page}-${width}-${scheme}.png`, Buffer.from(data, 'base64'));
      }
    }
  }
});
