// Text follows the text size of the browser (#777): a default size of 32 px (200%) at 390 px, in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes each page at 390 px and 200%.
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
const item = (status) => ({
  id: status, url: `https://example.com/a-rather-long-path/about/${status}`, title: `A link that is ${status}`, status, tags: ['rust', 'distributed-systems'],
  summary: status === 'summarised' ? 'Keep events small and versioned.' : null, capturedAt: '2026-12-01T10:00:00.000Z',
  progress: status === 'processing' ? { step: 'summarise', index: 3, total: 4 } : null,
});

// The parts that stick out of the screen or of their dialog, and the fields that are too narrow. Parts in a box that clips or scrolls them do not count.
const TOO_WIDE = `(() => {
  const root = document.querySelector('dialog[open]') ?? document.documentElement;
  const limit = root === document.documentElement ? 390 : root.getBoundingClientRect().right;
  const clipped = (e) => { for (let a = e.parentElement; a && a !== root && a !== document.body; a = a.parentElement) if (getComputedStyle(a).overflowX !== 'visible') return true; return false; };
  const out = [...root.querySelectorAll('*')]
    .filter((e) => e.checkVisibility() && !e.closest('.air, .visually-hidden') && (e.getBoundingClientRect().right > limit + 0.5 || (e.getBoundingClientRect().left < -0.5 && e.getBoundingClientRect().width > 0)) && !clipped(e))
    .map((e) => e.localName + (e.id ? '#' + e.id : '') + [...e.classList].map((c) => '.' + c).join('') + ' ' + Math.round(e.getBoundingClientRect().left) + '..' + Math.round(e.getBoundingClientRect().right));
  if (root.scrollWidth > root.clientWidth || (root === document.documentElement && root.scrollWidth > 390)) out.push('scrollWidth ' + root.scrollWidth);
  // A field with room for only one or two large letters is of no use.
  for (const e of root.querySelectorAll('input:is([type="text"], [type="search"], [type="url"], :not([type])), textarea')) {
    if (e.checkVisibility() && !e.closest('.visually-hidden') && e.clientWidth < 180) out.push('narrow ' + (e.id || e.name) + ' ' + e.clientWidth);
  }
  return out;
})()`;

async function fits(name) {
  await p.waitFor(`[...document.images].every((i) => i.complete)`, { what: 'images' });
  if (process.env.SHOT) {
    const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
    await writeFile(`${process.env.SHOT}-${name}.png`, Buffer.from(data, 'base64'));
  }
  assert.deepEqual(await p.evaluate(TOO_WIDE), [], name);
}

async function open(path, ready) {
  await p.goto(`${base}/${path}`);
  await p.waitFor(ready, { what: path });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
  await browser.send('Page.enable', {}, p.sessionId);
  // The setting of the browser for the text size: 32 px in place of 16 px.
  await browser.send('Page.setFontSizes', { fontSizes: { standard: 32 } }, p.sessionId);
  await browser.send('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 1, mobile: true }, p.sessionId);
});

beforeEach(async () => {
  Object.assign(mock.state, { admin: true, auth: true, setup: null });
  mock.state.items.clear();
  mock.state.queue.clear();
  mock.seed(STATUSES.map(item));
  mock.seedQueue(['summarised', 'processed', 'failed'].map((id) => ({ id, estimate: { seconds: 360, kind: 'read' } })));
  mock.state.topics = [{ id: 't1', name: 'Distributed systems', kind: 'topic', state: 'active', itemCount: 2, itemIds: ['summarised'], entities: [], digest: null }];
  mock.state.asks = [{ id: 'a1', question: 'What do I know about events?', status: 'answering', answer: null, citations: [], evidence: null, createdAt: '2026-12-01T10:00:00.000Z', answeredAt: null, error: null }];
  mock.state.users = [{ provider: 'github', userId: '1', login: 'octocat', name: 'Octo Cat', role: 'admin', status: 'active' }];
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('text is as large as the browser asks', async () => {
  await open('index.html', `document.querySelectorAll('#server-list li.item').length > 0`);
  assert.equal(await p.evaluate(`getComputedStyle(document.body).fontSize`), '32px');
});

test('the list, its filters and the Add dialog do not scroll sideways, and their fields keep room for text', async () => {
  await open('index.html', `document.querySelectorAll('#server-list li.item').length === ${STATUSES.length} && document.getElementById('settings-link') !== null`);
  await fits('list');
  await p.evaluate(`document.getElementById('filter-panel').open = true`);
  await fits('filters');
  await p.evaluate(`document.getElementById('filter-panel').open = false; document.querySelector('.row-menu').open = true`);
  await fits('row-menu');
  await p.evaluate(`document.querySelector('.account-menu').open = true`);
  await fits('account-menu');
  await p.waitFor(`[...document.querySelectorAll('.account-panel button')].some((b) => b.textContent.includes('token'))`, { what: 'the token entry' });
  await p.evaluate(`[...document.querySelectorAll('.account-panel button')].find((b) => b.textContent.includes('token')).click()`);
  await p.waitFor(`document.querySelector('dialog[open]') !== null`, { what: 'the token dialog' });
  await fits('tokens');
  await p.evaluate(`document.querySelector('dialog[open]').close(); document.getElementById('add-link').click()`);
  await p.waitFor(`document.querySelector('dialog[open]') !== null`, { what: 'the dialog' });
  await fits('add');
});

test('the other pages do not scroll sideways, and their fields keep room for text', async () => {
  const pages = {
    queue: ['queue.html', `document.querySelectorAll('#queue-list li').length > 0`],
    topics: ['topics.html', `document.querySelectorAll('#topics li').length > 0`],
    topic: ['topics.html?id=t1', `document.getElementById('topic-name').textContent === 'Distributed systems'`],
    ask: ['ask.html?ask=a1', `document.querySelector('#answer-body .squirrel-burying') !== null`],
    settings: ['settings.html', `document.querySelectorAll('#user-list li').length > 0 && !document.querySelector('form[data-section="claude"]').hidden && !document.getElementById('export-form').hidden`],
    note: ['note.html?id=none', `document.getElementById('status').textContent !== ''`],
  };
  for (const [name, [path, ready]] of Object.entries(pages)) {
    await open(path, `${ready} && document.getElementById('settings-link') !== null`);
    await fits(name);
  }
});

test('the note page with a share does not scroll sideways', async () => {
  await open('note.html?id=none', `document.getElementById('status').textContent !== ''`);
  await p.evaluate(`import('/lib/db.js').then((db) => db.putRecord({ id: 'shared', url: 'https://example.com/a-rather-long-path/about/sharing', title: 'A shared link', state: 'pending-note', schemaVersion: 2, capturedAt: new Date().toISOString(), updatedAt: new Date().toISOString() }))`);
  await open('note.html?id=shared', `!document.getElementById('share').hidden`);
  await fits('note-share');
});

test('the welcome of a visitor does not scroll sideways', async () => {
  mock.state.auth = false;
  await open('index.html', `!document.getElementById('welcome').hidden && document.querySelector('.oauth') !== null`);
  await fits('welcome');
});

test('each step of the setup page does not scroll sideways', async () => {
  mock.state.settings = { publicAddress: { source: 'server', isSet: true, value: 'https://squirrel.example.com' } };
  mock.state.setup = { key: 'test-setup-key', wrong: 0, unsaved: false, publicCheck: null, checkResult: { result: 'ok', detail: null } };
  await open('setup', `document.querySelector('[data-step="key"]')?.hidden === false`);
  await fits('setup-key');
  // The steps are static: show each one in turn.
  const steps = await p.evaluate(`[...document.querySelectorAll('[data-step]')].map((e) => e.dataset.step)`);
  for (const step of steps) {
    await p.evaluate(`document.querySelectorAll('[data-step]').forEach((e) => { e.hidden = e.dataset.step !== '${step}'; })`);
    await fits(`setup-${step}`);
  }
  // The first step with the file, its password and the progress of the upload.
  await p.evaluate(`document.querySelectorAll('[data-step]').forEach((e) => { e.hidden = e.dataset.step !== 'start'; }); document.getElementById('bring').hidden = document.getElementById('upload').hidden = false`);
  await fits('setup-bring');
});
