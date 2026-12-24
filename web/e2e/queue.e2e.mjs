// The Queue view (#481) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the 360 px and 1280 px screenshots.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const ITEMS = [
  { id: 'q-web', url: 'https://example.com/event-sourcing', title: 'Event sourcing without the pain', sourceType: 'web', tags: ['architecture'], status: 'summarised', summary: 'Keep events small and versioned, and rebuild read models from them.' },
  { id: 'q-yt', url: 'https://www.youtube.com/watch?v=abc', title: 'A talk on <b>local-first</b> software', sourceType: 'youtube', tags: ['video', 'sync'], status: 'summarised', summary: 'Why the device should own the data, and what <img src=x onerror="window.pwned=1"> sync has to solve.' },
  { id: 'q-pod', url: 'https://podcasts.example.com/42', title: 'The podcast episode on queues', sourceType: 'podcast', tags: ['architecture'], status: 'summarised', summary: 'Back pressure, leases and poison messages in plain words.' },
];
const ENTRIES = [
  { id: 'q-web', queuedAt: '2026-12-01T10:00:00.000Z', estimate: { seconds: 360, kind: 'read' } },
  { id: 'q-yt', queuedAt: '2026-12-02T10:00:00.000Z', estimate: { seconds: 2520, kind: 'watch' } },
  { id: 'q-pod', queuedAt: '2026-12-03T10:00:00.000Z', estimate: { seconds: 3900, kind: 'listen' } },
];

const cards = () => p.evaluate(`[...document.querySelectorAll('#queue-list li')].map((li) => li.dataset.id)`);
const shows = (ids) => p.waitFor(`[...document.querySelectorAll('#queue-list li')].map((li) => li.dataset.id).join() === '${ids.join()}'`, { what: `cards ${ids}` });
const press = (id, label) => p.evaluate(`[...document.querySelectorAll('#queue-list li[data-id="${id}"] button')].find((b) => b.textContent === '${label}').click()`);
async function until(fn, what, timeout = 10000) {
  const end = Date.now() + timeout;
  while (Date.now() < end) {
    const value = fn();
    if (value) return value;
    await new Promise((r) => setTimeout(r, 100));
  }
  throw new Error(`Timed out waiting for: ${what}`);
}
const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const statusHas = (text) => p.waitFor(`document.getElementById('queue-status').textContent.includes('${text}')`, { what: `status ${text}` });

async function open(search = '') {
  await p.goto(`${base}/queue.html${search}`);
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  mock.state.offline = false;
  mock.state.items.clear();
  mock.state.queue.clear();
  mock.state.requests.length = 0;
  mock.seed(ITEMS);
  mock.seedQueue(ENTRIES);
  mock.state.topics = [{ id: 't1', name: 'Distributed systems', itemIds: ['q-pod'] }];
  await width(360);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('the list page links to the queue with the unread count', async () => {
  await p.goto(`${base}/index.html`);
  await p.waitFor(`document.getElementById('queue-count').textContent === '3'`, { what: 'unread count' });
  assert.equal(await p.evaluate(`document.querySelector('header').scrollWidth <= 360`), true);
  assert.equal(await p.evaluate(`document.getElementById('queue-count').closest('a').getAttribute('href')`), '/queue.html');
});

test('cards show source, estimate, summary and tags as text; one column at 360 px', async () => {
  await open();
  await shows(['q-pod', 'q-yt', 'q-web']);
  const text = await p.evaluate(`document.querySelector('[data-id="q-yt"]').textContent`);
  for (const part of ['youtube', '42 min watch', '<b>local-first</b>', 'Why the device', 'video', 'sync']) assert.ok(text.includes(part), part);
  assert.ok(text.includes('<img src=x onerror="window.pwned=1">'), 'summary markup as text');
  assert.equal(await p.evaluate(`document.querySelectorAll('#queue-list img, #queue-list b').length`), 0);
  assert.equal(await p.evaluate(`document.documentElement.scrollWidth <= 360`), true);
  assert.equal(await p.evaluate(`getComputedStyle(document.getElementById('queue-detail')).display`), 'none');
});

test('Done removes one card; Archive removes another and sends the PATCH', async () => {
  await open();
  await shows(['q-pod', 'q-yt', 'q-web']);
  await press('q-yt', 'Done');
  assert.deepEqual(await cards(), ['q-pod', 'q-web']); // at once
  await press('q-web', 'Archive');
  await shows(['q-pod']);
  // The cards leave before the page sends the requests, so wait for both: a reload can drop an unsent one.
  const sent = (method, path) => mock.state.requests.find((r) => r.method === method && r.path === path);
  await until(() => sent('POST', '/api/captures/q-yt/done'), 'POST done');
  const patch = await until(() => sent('PATCH', '/api/captures/q-web'), 'PATCH archive');
  await open(); // the server has both
  await shows(['q-pod']);
  assert.deepEqual(patch.body, { archived: true });
});

test('a failed Done and a failed Archive bring the card back in its place', async () => {
  await open();
  await shows(['q-pod', 'q-yt', 'q-web']);
  mock.state.queueFailures = 1;
  await press('q-yt', 'Done');
  await statusHas('Done failed');
  assert.deepEqual(await cards(), ['q-pod', 'q-yt', 'q-web']);
  mock.state.offline = true;
  await press('q-pod', 'Archive');
  await statusHas('You are offline');
  assert.deepEqual(await cards(), ['q-pod', 'q-yt', 'q-web']);
});

test('the sort switch reorders, and the topic and tag filters narrow', async () => {
  await open();
  await shows(['q-pod', 'q-yt', 'q-web']);
  await p.evaluate(`document.querySelector('#queue-sort input[value="oldest"]').click()`);
  await shows(['q-web', 'q-yt', 'q-pod']);
  await p.waitFor(`document.querySelector('#topic-filter button') !== null`, { what: 'topic chip' });
  await p.evaluate(`document.querySelector('#topic-filter button').click()`);
  await shows(['q-pod']);
  assert.equal(await p.evaluate(`location.search`), '?sort=oldest&topic=t1');
  await open();
  await p.waitFor(`document.querySelector('#tag-filter-options button[aria-label="Filter by tag architecture"]') !== null`, { what: 'tag chip' });
  await p.evaluate(`document.querySelector('#tag-filter-options button[aria-label="Filter by tag architecture"]').click()`);
  await shows(['q-pod', 'q-web']);
});

test('"Load more" adds the next page', async () => {
  const ids = Array.from({ length: 52 }, (_, i) => `n${String(i).padStart(2, '0')}`);
  mock.state.queue.clear();
  mock.seed(ids.map((id) => ({ id, url: `https://example.com/${id}`, status: 'summarised' })));
  mock.seedQueue(ids.map((id) => ({ id, queuedAt: '2026-12-01T10:00:00.000Z' })));
  await open();
  await p.waitFor(`document.querySelectorAll('#queue-list li').length === 50`, { what: 'first page' });
  await p.evaluate(`document.getElementById('more').click()`);
  await p.waitFor(`document.querySelectorAll('#queue-list li').length === 52 && document.getElementById('more').hidden`, { what: 'second page' });
});

test('a restored page shows the sort of its URL again', async () => {
  await open();
  await shows(['q-pod', 'q-yt', 'q-web']);
  // The state that Back restores from the back/forward cache: the other radio is still checked.
  const value = await p.evaluate(`(() => {
    document.querySelector('#queue-sort input[value="oldest"]').checked = true;
    dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));
    return document.querySelector('#queue-sort input:checked').value;
  })()`);
  assert.equal(value, 'newest');
});

test('removing the last card while "Load more" runs loads the page once', async () => {
  const ids = Array.from({ length: 52 }, (_, i) => `n${String(i).padStart(2, '0')}`);
  mock.state.queue.clear();
  mock.seed(ids.map((id) => ({ id, url: `https://example.com/${id}`, status: 'summarised' })));
  mock.seedQueue(ids.map((id) => ({ id, queuedAt: '2026-12-01T10:00:00.000Z' })));
  await open();
  await p.waitFor(`document.querySelectorAll('#queue-list li').length === 50`, { what: 'first page' });
  // Hold the next page until release(). Remove all visible cards while it is on its way.
  await p.evaluate(`(() => {
    const real = window.fetch;
    const gate = new Promise((resolve) => { window.release = resolve; });
    window.pages = 0;
    window.fetch = async (url, options) => {
      if (String(url).includes('continuationToken')) { window.pages++; await gate; }
      return real(url, options);
    };
    document.getElementById('more').click();
  })()`);
  await p.evaluate(`document.querySelectorAll('#queue-list button.primary').forEach((b) => b.click())`);
  await p.evaluate(`window.release()`);
  await p.waitFor(`document.querySelectorAll('#queue-list li').length === 2`, { what: 'second page' });
  assert.equal(await p.evaluate(`window.pages`), 1);
});

test('a failure message stays when the next page arrives after it', async () => {
  const ids = Array.from({ length: 52 }, (_, i) => `n${String(i).padStart(2, '0')}`);
  mock.state.queue.clear();
  mock.seed(ids.map((id) => ({ id, url: `https://example.com/${id}`, status: 'summarised' })));
  mock.seedQueue(ids.map((id) => ({ id, queuedAt: '2026-12-01T10:00:00.000Z' })));
  await open();
  await p.waitFor(`document.querySelectorAll('#queue-list li').length === 50`, { what: 'first page' });
  await p.evaluate(`(() => {
    const real = window.fetch;
    const gate = new Promise((resolve) => { window.release = resolve; });
    window.fetch = async (url, options) => {
      if (String(url).includes('continuationToken')) await gate;
      return real(url, options);
    };
    document.getElementById('more').click();
  })()`);
  mock.state.queueFailures = 1;
  await p.evaluate(`document.querySelector('#queue-list button.primary').click()`);
  await statusHas('Done failed');
  await p.evaluate(`window.release()`);
  await p.waitFor(`document.querySelectorAll('#queue-list li').length === 52`, { what: 'second page' });
  assert.ok((await p.evaluate(`document.getElementById('queue-status').textContent`)).includes('Done failed'));
});

test('a topic filter without a matching topic can be removed', async () => {
  mock.state.topics = [];
  await open('?topic=gone');
  await p.waitFor(`document.querySelector('#topic-filter button[aria-label="Remove topic filter"]') !== null`, { what: 'fallback chip' });
  await p.evaluate(`document.querySelector('#topic-filter button').click()`);
  await shows(['q-pod', 'q-yt', 'q-web']);
  assert.equal(await p.evaluate(`location.search`), '');
});

test('at 1280 px a title opens the item beside the list; Done clears it', async () => {
  await width(1280);
  await open();
  await shows(['q-pod', 'q-yt', 'q-web']);
  await p.evaluate(`document.querySelector('[data-id="q-yt"] h3 a').click()`);
  await p.waitFor(`document.getElementById('queue-detail').textContent.includes('youtube.com/watch')`, { what: 'detail' });
  const [list, pane] = await p.evaluate(`['queue-list', 'queue-detail'].map((id) => { const r = document.getElementById(id).getBoundingClientRect(); return { left: r.left, right: r.right }; })`);
  assert.ok(pane.left >= list.right);
  const detail = `document.getElementById('queue-detail')`;
  assert.ok((await p.evaluate(`${detail}.textContent`)).includes('<img src=x onerror="window.pwned=1">'), 'summary markup as text');
  assert.equal(await p.evaluate(`${detail}.querySelectorAll('img').length`), 0);
  await press('q-yt', 'Done');
  await p.waitFor(`document.getElementById('queue-detail').textContent.startsWith('Select')`, { what: 'detail cleared' });
});

test('proof shots at 360 px and 1280 px (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT not set');
  for (const w of [360, 1280]) {
    await width(w);
    await open();
    await shows(['q-pod', 'q-yt', 'q-web']);
    await p.waitFor(`document.querySelector('#topic-filter button') && document.querySelector('#tag-filter-options button')`, { what: 'filters' });
    if (w === 1280) {
      await p.evaluate(`document.querySelector('[data-id="q-yt"] h3 a').click()`);
      await p.waitFor(`document.getElementById('queue-detail').textContent.includes('youtube.com/watch')`, { what: 'detail' });
    }
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
    await writeFile(`${process.env.SHOT}-${w}.png`, Buffer.from(data, 'base64'));
  }
});
