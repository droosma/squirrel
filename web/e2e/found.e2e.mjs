// "found via", Related and the links of an item (#676, contract v17) in headless Chromium against the mock API.
// Run: cd web && npm run e2e. SHOT=<path prefix> also writes the 390 px and 1280 px screenshots.
import { after, before, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { writeFile } from 'node:fs/promises';
import { launch } from './browser.mjs';
import { createMockApi } from './mock-api.mjs';

let mock;
let base;
let browser;
let p;

const tool = (name, repo, status = 'confirmed') => ({ kind: 'tool', label: 'Tools', name, status, url: repo && `https://github.com/${repo}`, title: repo });
const TOOLS = [
  tool('Google Workspace CLI', 'googleworkspace/cli'),
  tool('uv', 'astral-sh/uv'),
  tool('Excalidraw <b>MCP</b>', 'excalidraw/excalidraw-mcp', 'guess'),
  tool('Some Tool', null, 'none'),
];
const REEL = {
  id: 'reel', url: 'https://www.instagram.com/reel/abc/', title: 'Four tools for agents', sourceType: 'instagram', status: 'summarised',
  summary: 'A reel that shows four tools.', capturedAt: '2026-12-03T10:00:00.000Z', things: TOOLS,
  links: [{ url: 'https://github.com/astral-sh/uv', status: 'confirmed', title: 'astral-sh/uv' }],
  related: [
    { id: 'video', title: 'Agents in the terminal', url: 'https://www.youtube.com/watch?v=abc', sourceType: 'youtube', relation: 'mentions' },
    { id: 'repo', title: 'googleworkspace/cli', url: 'https://github.com/googleworkspace/cli', sourceType: 'github', relation: 'mentions' },
  ],
};
const foundVia = { id: 'reel', title: 'Four tools for agents' };
const ITEMS = [
  REEL,
  { id: 'video', url: 'https://www.youtube.com/watch?v=abc', title: 'Agents in the terminal', sourceType: 'youtube', status: 'summarised', capturedAt: '2026-12-02T10:00:00.000Z', client: 'squirrel/found', foundVia },
  { id: 'repo', url: 'https://github.com/googleworkspace/cli', title: 'googleworkspace/cli', sourceType: 'github', status: 'summarised', capturedAt: '2026-12-01T10:00:00.000Z', client: 'squirrel/found', foundVia },
];

const row = (id) => `document.querySelector('#server-list li.item[data-id="${id}"]')`;
const width = (w) => browser.send('Emulation.setDeviceMetricsOverride', { width: w, height: 900, deviceScaleFactor: 1, mobile: false }, p.sessionId);
const noSideScroll = () => p.evaluate(`document.documentElement.scrollWidth <= window.innerWidth`);
async function open(search = '', id = 'reel') {
  await p.goto(`${base}/index.html${search}`);
  await p.waitFor(`${row(id)} !== null`, { what: `row ${id}` });
}

before(async () => {
  mock = createMockApi();
  base = await mock.listen();
  browser = await launch({ extraArgs: process.env.CI ? ['--no-sandbox'] : [] });
  p = await browser.newPage();
});

beforeEach(async () => {
  mock.state.items.clear();
  mock.seed(structuredClone(ITEMS));
  await width(390);
});

after(async () => {
  await browser?.close();
  await mock?.close();
});

test('a row does not list the things of an item, and no link that a thing shows already', async () => {
  await open();
  assert.equal(await p.evaluate(`${row('reel')}.querySelectorAll('.tools, .things, .links, .related').length`), 0);
  assert.equal(await noSideScroll(), true);
});

test('a found item shows "found via" and opens its source', async () => {
  await open();
  assert.equal(await p.evaluate(`document.querySelectorAll('#server-list .found-via').length`), 0, 'the overview says it in a search only');
  await open('?q=terminal', 'video');
  const badge = `${row('video')}.querySelector('.found-via')`;
  assert.equal(await p.evaluate(`${badge}.textContent`), 'found via Four tools for agents');
  await p.evaluate(`${badge}.click()`);
  await p.waitFor(`location.search === '?item=reel' && ${row('reel')} !== null`, { what: 'source item' });
});

test('without things and edges a row has no new part', async () => {
  mock.state.items.clear();
  mock.seed([{ id: 'plain', url: 'https://example.com/a', title: 'Plain', status: 'summarised', things: null, foundVia: null, related: null }]);
  await open('', 'plain');
  assert.equal(await p.evaluate(`${row('plain')}.querySelectorAll('.related, .found-via, .section-head, .links').length`), 0);
});

test('the item page lists Related, also after a change of the item', async () => {
  await open('?item=reel');
  const related = () => p.evaluate(`[...${row('reel')}.querySelectorAll('.related li')].map((li) => [li.querySelector('.badge').textContent, li.querySelector('a').textContent, li.querySelector('a').getAttribute('href')])`);
  const expected = [
    ['youtube', 'Agents in the terminal', '/index.html?item=video'],
    ['github', 'googleworkspace/cli', '/index.html?item=repo'],
  ];
  assert.deepEqual(await related(), expected);
  assert.equal(await noSideScroll(), true);
  await p.evaluate(`[...${row('reel')}.querySelectorAll('button')].find((b) => b.textContent === 'Archive').click()`);
  await p.waitFor(`[...${row('reel')}.querySelectorAll('button')].some((b) => b.textContent === 'Unarchive')`, { what: 'archived row' });
  assert.deepEqual(await related(), expected);
});

test('parts that arrive in a later poll take the same order as after a reload, and the focus stays', async () => {
  const other = { url: 'https://example.com/post', status: 'confirmed', title: 'A post' };
  Object.assign(mock.state.items.get('reel'), { status: 'processing', things: null, summary: null, links: null, foundVia: { id: 'video', title: 'Agents in the terminal' } });
  await open('?item=reel');
  const order = () => p.evaluate(`[...${row('reel')}.children].map((e) => e.className).filter((c) => ['summary', 'links', 'related'].includes(c))`);
  await p.waitFor(`${row('reel')}.querySelector('.run-progress') !== null`, { what: 'running row' });
  assert.deepEqual(await order(), ['related']);
  await p.evaluate(`${row('reel')}.querySelector('.found-via').focus()`);
  mock.state.items.get('reel').links = [other];
  await p.waitFor(`${row('reel')}.querySelector('.links') !== null`, { what: 'links', timeout: 10000 });
  assert.deepEqual(await order(), ['links', 'related']);
  mock.state.items.get('reel').summary = REEL.summary;
  await p.waitFor(`${row('reel')}.querySelector('p.summary') !== null`, { what: 'summary', timeout: 20000 });
  assert.deepEqual(await order(), ['summary', 'links', 'related']);
  assert.equal(await p.evaluate(`document.activeElement === ${row('reel')}.querySelector('.found-via')`), true);
});

test('proof shots at 390 px and 1280 px (SHOT only)', async (t) => {
  if (!process.env.SHOT) return t.skip('SHOT not set');
  for (const w of [390, 1280]) {
    await width(w);
    for (const [name, search] of [['list', ''], ['item', '?item=reel']]) {
      await open(search);
      await p.evaluate(`document.fonts.ready.then(() => true)`);
      const { data } = await browser.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, p.sessionId);
      await writeFile(`${process.env.SHOT}-${name}-${w}.png`, Buffer.from(data, 'base64'));
    }
  }
});
